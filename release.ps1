# Publishes a release that every installed copy of the mod picks up on its next game start.
#   1. Bump Version in src/Plugin.cs and commit your changes.
#   2. powershell -ExecutionPolicy Bypass -File release.ps1 -Notes "What changed"
param(
    [string]$Notes = "",
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\TankMechanicSimulator"
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

function Find-Tool($name, $fallbacks) {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($f in $fallbacks) { $hit = Get-Item $f -ErrorAction SilentlyContinue | Select-Object -Last 1; if ($hit) { return $hit.FullName } }
    throw "$name not found"
}
$git = Find-Tool git @("$env:LOCALAPPDATA\GitHubDesktop\app-*\resources\app\git\cmd\git.exe")
$gh  = Find-Tool gh  @("C:\Program Files\GitHub CLI\gh.exe")
# gh shells out to git and needs it on PATH (GitHub Desktop's git isn't by default).
$env:PATH = (Split-Path $git) + ";" + $env:PATH

$version = (Select-String -Path "$root\src\Plugin.cs" -Pattern 'Version = "([^"]+)"').Matches[0].Groups[1].Value
$tag = "v$version"

Push-Location $root
try {
    if (& $git status --porcelain) { throw "Uncommitted changes. Commit first so the release matches the source." }
    if (& $git tag --list $tag) { throw "Tag $tag already exists. Bump Version in src/Plugin.cs." }
    & $gh auth status *> $null
    if ($LASTEXITCODE -ne 0) { throw "gh is not logged in. Run: gh auth login" }

    & "$root\pack.ps1" -GameDir $GameDir
    $zip = "$root\dist\TMSMultiplayer-$version.zip"
    $dll = "$root\dist\TMSMultiplayer.dll"

    & $git tag -a $tag -m "TMS Multiplayer $version"
    & $git push origin HEAD $tag
    if ($LASTEXITCODE -ne 0) { throw "git push failed" }

    if (-not $Notes) { $Notes = "TMS Multiplayer $version" }
    $body = "$Notes`n`n**New install:** download ``TMSMultiplayer-$version.zip`` and follow INSTALL.txt inside.`n**Already installed:** the mod updates itself on the next game start; restart once more to load it."
    # Notes go through a file: Windows PowerShell mangles quotes in arguments to native programs.
    $notesFile = "$root\dist\release-notes.md"
    [IO.File]::WriteAllText($notesFile, $body, (New-Object Text.UTF8Encoding $false))
    & $gh release create $tag $zip $dll --title "TMS Multiplayer $version" --notes-file $notesFile
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed (tag $tag is already pushed; rerun just this gh command)" }
    Write-Host "Released $tag"
} finally { Pop-Location }
