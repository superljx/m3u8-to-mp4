param([string] $ArchivePath)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$release = 'autobuild-2026-12-08-12-40'
$asset = 'ffmpeg-n8.1.4-6-gb017be31ff-win64-lgpl-shared-8.1.zip'
$sha256 = '9ad71ca0c687150d5fd831acd5a775722d8824f531fbdb84e2bea47bf06fbb33'
$downloadUrl = "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/$release/$asset"
$target = Join-Path (Split-Path $PSScriptRoot) 'tools/ffmpeg/win-x64'
$marker = Join-Path $target 'SOURCE.txt'

if ((Test-Path (Join-Path $target 'ffmpeg.exe')) -and
    (Test-Path (Join-Path $target 'ffprobe.exe')) -and
    (Test-Path (Join-Path $target 'avformat-*.dll')) -and
    (Test-Path $marker) -and (Select-String -LiteralPath $marker -SimpleMatch $sha256 -Quiet)) {
    Write-Output "FFmpeg is ready: $target"
    return
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$download = [string]::IsNullOrWhiteSpace($ArchivePath)
$tempZip = if ($download) {
    Join-Path ([IO.Path]::GetTempPath()) "m3u8-ffmpeg-$([guid]::NewGuid().ToString('N')).zip"
} else { (Resolve-Path -LiteralPath $ArchivePath).Path }
try {
    if ($download) {
        Write-Output "Downloading $asset"
        & "$env:SystemRoot/System32/curl.exe" --fail --location --silent --show-error --connect-timeout 30 --max-time 900 `
            --retry 2 --output $tempZip $downloadUrl
        if ($LASTEXITCODE) { throw "FFmpeg download failed (curl exit $LASTEXITCODE)." }
    }
    if ((Get-FileHash -LiteralPath $tempZip -Algorithm SHA256).Hash -ne $sha256) {
        throw 'FFmpeg download checksum does not match.'
    }

    $archive = [IO.Compression.ZipFile]::OpenRead($tempZip)
    try {
        New-Item -ItemType Directory -Path $target -Force | Out-Null
        foreach ($name in @('ffmpeg.exe', 'ffprobe.exe')) {
            $entry = $archive.Entries | Where-Object { $_.FullName.EndsWith("/bin/$name") } | Select-Object -First 1
            if (-not $entry) { throw "FFmpeg archive is missing $name." }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $target $name), $true)
        }
        $libraries = @($archive.Entries | Where-Object { $_.FullName -match '/bin/[^/]+\.dll$' })
        if (-not ($libraries.Name -like 'avformat-*.dll')) { throw 'FFmpeg archive is missing media libraries.' }
        foreach ($entry in $libraries) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $target $entry.Name), $true)
        }
        foreach ($entry in $archive.Entries | Where-Object { $_.Name -match '^(LICENSE|COPYING)([.-]|$)' }) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $target $entry.Name), $true)
        }
    }
    finally { $archive.Dispose() }

    @(
        'FFmpeg and ffprobe from FFmpeg-Builds, Windows x64 shared LGPL build.'
        "Release asset: $downloadUrl"
        "Asset SHA-256: $sha256"
        "Build release: https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/$release"
        'FFmpeg source revision: https://github.com/FFmpeg/FFmpeg/tree/b017be31ff'
        'FFmpeg licensing information: https://ffmpeg.org/legal.html'
    ) | Set-Content -LiteralPath $marker -Encoding UTF8
    Write-Output "FFmpeg is ready: $target"
}
finally {
    if ($download -and (Test-Path -LiteralPath $tempZip)) { Remove-Item -LiteralPath $tempZip }
}
