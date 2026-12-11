# Builds the release downloads into release\<version>\:
#   Glider-<version>-win-x64.zip   the app folder (extract and run)
#   Glider-<version>-win-x64.exe   the same app as one file
#   SHA256SUMS.txt                 checksums of both
# Both carry their own .NET (self-contained), so users need nothing installed. The exe is
# not compressed: compressed, its code would be unpacked into memory on every start.
# The version comes from <Version> in GlideWidget.csproj. Nothing is uploaded; see
# docs/releasing.md for the rest.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\release.ps1

param(
    [string]$Dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src\GlideWidget\GlideWidget.csproj'
if (-not (Test-Path $Dotnet)) { $Dotnet = 'dotnet' }

$version = ([xml](Get-Content $project)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> in $project" }
$name = "Glider-$version-win-x64"
$out = Join-Path $root "release\$version"
$work = Join-Path $out 'work'
Write-Host "Building $name"

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory $out | Out-Null

$common = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:DebugType=none', '-p:DebugSymbols=false', '--nologo', '-v', 'minimal')

# The folder, zipped with a Glider folder inside, so extracting gives Glider\GlideWidget.exe.
$folder = Join-Path $work 'folder\Glider'
& $Dotnet @common -o $folder
if ($LASTEXITCODE -ne 0) { throw 'Folder publish failed' }
@"
Glider $version

Run GlideWidget.exe. Keep this folder somewhere permanent, for example
%LOCALAPPDATA%\Programs\Glider, not in Downloads.

Windows may say "Windows protected your PC" because the app isn't signed:
click More info, then Run anyway. It asks only once.

Settings: %APPDATA%\GlideWidget\config.json (tray menu > Open config).
Log: %LOCALAPPDATA%\GlideWidget\log.txt.
To update, exit Glider from the tray and replace this folder; settings are kept.
To uninstall, exit Glider and delete this folder (and the two GlideWidget folders above).
"@ | Set-Content (Join-Path $folder 'README.txt') -Encoding UTF8
# Entries are added one by one: Windows PowerShell's CreateFromDirectory writes backslashes
# into the paths, which other unzip tools mishandle.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$zip = Join-Path $out "$name.zip"
$base = (Split-Path $folder).Length + 1
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem $folder -Recurse -File) {
        $entry = $file.FullName.Substring($base).Replace('\', '/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
    }
} finally {
    $archive.Dispose()
}

# One file. WPF's native parts can't run from inside the bundle; .NET unpacks them to a
# temp folder on first start.
$single = Join-Path $work 'single'
& $Dotnet @common -o $single -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false
if ($LASTEXITCODE -ne 0) { throw 'Single-file publish failed' }
$exe = Join-Path $out "$name.exe"
Copy-Item (Join-Path $single 'GlideWidget.exe') $exe

$sums = foreach ($file in @($zip, $exe)) {
    "$((Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant())  $(Split-Path $file -Leaf)"
}
$sums | Set-Content (Join-Path $out 'SHA256SUMS.txt') -Encoding ASCII

Remove-Item $work -Recurse -Force
Write-Host ''
Get-ChildItem $out | ForEach-Object { '{0,-34} {1,8:N1} MB' -f $_.Name, ($_.Length / 1MB) }
Write-Host "`nIn $out"
