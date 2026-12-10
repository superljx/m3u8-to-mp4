$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$target = Join-Path $root 'artifacts/M3U8-to-MP4-win-x64'
$archive = "$target.zip"

& (Join-Path $PSScriptRoot 'Get-FFmpeg.ps1')
& dotnet publish (Join-Path $root 'src/M3u8ToMp4.App/M3u8ToMp4.App.csproj') `
    -c Release -r win-x64 --self-contained true -o $target
if ($LASTEXITCODE) { throw "dotnet publish failed (exit $LASTEXITCODE)." }
foreach ($name in @('M3u8ToMp4.App.exe', 'ffmpeg/ffmpeg.exe', 'ffmpeg/ffprobe.exe', 'ffmpeg/SOURCE.txt')) {
    if (-not (Test-Path -LiteralPath (Join-Path $target $name))) { throw "Missing packaged file: $name" }
}
Compress-Archive -LiteralPath $target -DestinationPath $archive -CompressionLevel Fastest -Force
Write-Output "Package: $archive"
