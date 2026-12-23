# Builds the release artifacts of PrivateNetRouting into artifacts/: a self-contained publish
# of both projects (the .NET runtime is bundled), the portable zip and the Inno Setup
# installer. The GitHub Actions release workflow runs this same script on a version tag.
# Usage: pwsh -NoProfile -File packaging/make-release.ps1 [-IsccPath <path>]

param(
    # Explicit path to ISCC.exe; the standard Inno Setup 6 locations are probed by default.
    [string]$IsccPath = "",

    # Allow packaging from a dirty working tree (a local smoke build); release builds require a clean tree.
    [switch]$AllowDirty
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $repoRoot "artifacts"
$staging = Join-Path $artifacts "staging"

# Directory.Build.props is the single source of the version (the release tag must match it).
$props = Get-Content (Join-Path $repoRoot "Directory.Build.props") -Raw
$version = [regex]::Match($props, "<Version>([^<]+)</Version>").Groups[1].Value
if (-not $version)
{
    throw "Version not found in Directory.Build.props"
}

if ($env:GITHUB_REF_NAME -and $env:GITHUB_REF_NAME -ne "v$version")
{
    throw "release tag $env:GITHUB_REF_NAME does not match Directory.Build.props version $version"
}

if (-not $AllowDirty -and (Test-Path (Join-Path $repoRoot ".git")))
{
    $dirty = & git -C $repoRoot status --porcelain
    if ($LASTEXITCODE -ne 0)
    {
        throw "cannot check the working tree with git"
    }

    if ($dirty)
    {
        throw "the working tree is not clean — commit or stash the changes first (or pass -AllowDirty for a local smoke build)"
    }
}

# clean only what this script produces; other files in artifacts/ are the owner's working files
Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $artifacts "PrivateNetRouting-*") -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $artifacts "SHA256SUMS") -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $staging -Force | Out-Null

# Both exes live in one directory: the GUI and pnr.exe share the bundled runtime.
foreach ($project in @("PrivateNetRouting.App", "PrivateNetRouting.Cli"))
{
    dotnet publish (Join-Path $repoRoot "src/$project") -c Release -r win-x64 --self-contained true `
        -p:ContinuousIntegrationBuild=true -o $staging
    if ($LASTEXITCODE -ne 0)
    {
        throw "dotnet publish failed for $project"
    }
}

# Keep the license and third-party notices in every distributed artifact.
foreach ($notice in @("LICENSE", "THIRD-PARTY-NOTICES.md"))
{
    Copy-Item (Join-Path $repoRoot $notice) (Join-Path $staging $notice) -Force
}

$zip = Join-Path $artifacts "PrivateNetRouting-$version-win-x64.zip"
# A deterministic archive: entries sorted by relative path, fixed timestamp, stable compression.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::Open($zip, [System.IO.Compression.ZipArchiveMode]::Create)
try
{
    $stagingRoot = [System.IO.Path]::GetFullPath($staging).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $fixedTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
    $files = Get-ChildItem $staging -Recurse -File | Sort-Object { $_.FullName.Substring($stagingRoot.Length) }
    foreach ($file in $files)
    {
        $entryName = $file.FullName.Substring($stagingRoot.Length).Replace('\', '/')
        # not CreateEntryFromFile: the timestamp can only be set before the entry is written
        $entry = $archive.CreateEntry($entryName, [System.IO.Compression.CompressionLevel]::Optimal)
        $entry.LastWriteTime = $fixedTime
        $source = [System.IO.File]::OpenRead($file.FullName)
        try
        {
            $target = $entry.Open()
            try { $source.CopyTo($target) } finally { $target.Dispose() }
        }
        finally
        {
            $source.Dispose()
        }
    }
}
finally
{
    $archive.Dispose()
}

$iscc = if ($IsccPath -ne "")
{
    $IsccPath
}
else
{
    @(
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc)
{
    throw "ISCC.exe not found: install Inno Setup 6 or pass -IsccPath"
}

& $iscc "/DAppVersion=$version" (Join-Path $PSScriptRoot "setup.iss")
if ($LASTEXITCODE -ne 0)
{
    throw "ISCC failed"
}

Get-ChildItem $artifacts -File | Select-Object Name, @{ Name = "MB"; Expression = { [math]::Round($_.Length / 1MB, 1) } }
