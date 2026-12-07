# Builds TMSMultiplayer and packs a ready-to-install zip: BepInEx 5 + the plugin + install notes.
# Usage: powershell -ExecutionPolicy Bypass -File pack.ps1 [-GameDir "D:\...\TankMechanicSimulator"]
param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\TankMechanicSimulator"
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

# Version from Plugin.cs so the zip name always matches the build.
$version = (Select-String -Path "$root\src\Plugin.cs" -Pattern 'Version = "([^"]+)"').Matches[0].Groups[1].Value

dotnet build "$root\TMSMultiplayer.csproj" -c Release -nologo -p:Deploy=false -p:GameDir="$GameDir"
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

$stage = Join-Path $root "dist\stage"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force "$stage\BepInEx\core", "$stage\BepInEx\plugins\TMSMultiplayer" | Out-Null

# BepInEx loader: only the pristine release files, never config/, cache/ or logs from this machine.
foreach ($f in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'changelog.txt') {
    Copy-Item (Join-Path $GameDir $f) $stage
}
Copy-Item "$GameDir\BepInEx\core\*" "$stage\BepInEx\core"

Copy-Item "$root\bin\Release\net472\TMSMultiplayer.dll" "$stage\BepInEx\plugins\TMSMultiplayer"
Copy-Item "$root\INSTALL.txt" $stage

$zip = Join-Path $root "dist\TMSMultiplayer-$version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
# Entries added by hand with '/' separators: Compress-Archive and ZipFile.CreateFromDirectory on
# .NET Framework write backslash paths, which some unzippers turn into flat files.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    Get-ChildItem $stage -Recurse -File -Force | ForEach-Object {
        $name = $_.FullName.Substring($stage.Length + 1).Replace('\', '/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $_.FullName, $name, [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $archive.Dispose() }
Remove-Item $stage -Recurse -Force

# Bare DLL: the release asset the in-mod updater downloads.
Copy-Item "$root\bin\Release\net472\TMSMultiplayer.dll" (Join-Path $root "dist\TMSMultiplayer.dll") -Force
Write-Host "Packed $zip"
