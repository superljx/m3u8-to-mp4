param(
    [string] $FFmpegDirectory,
    [string] $CondaPackageCache
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$target = Join-Path $root 'artifacts'
$work = Join-Path $target ("portable-build-" + [guid]::NewGuid().ToString('N'))
$mediaRuntime = Join-Path $work 'ffmpeg'
$publish = Join-Path $work 'publish'
New-Item -ItemType Directory -Path $mediaRuntime -Force | Out-Null

if (-not $FFmpegDirectory) {
    & (Join-Path $PSScriptRoot 'Get-FFmpeg.ps1')
    $FFmpegDirectory = Join-Path $root 'tools/ffmpeg/win-x64'
}
$ffmpegBin = (Resolve-Path -LiteralPath $FFmpegDirectory).Path
$inputs = @('ffmpeg.exe', 'ffprobe.exe')
foreach ($name in $inputs) {
    if (-not (Test-Path -LiteralPath (Join-Path $ffmpegBin $name) -PathType Leaf)) { throw "Missing $name in $ffmpegBin." }
}

if ($CondaPackageCache) {
    $objdump = (Get-Command objdump.exe -ErrorAction Stop).Source
    $files = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $remaining = [Collections.Generic.Queue[string]]::new()
    foreach ($name in $inputs) { $remaining.Enqueue($name) }
    while ($remaining.Count -gt 0) {
        $name = $remaining.Dequeue()
        $path = Join-Path $ffmpegBin $name
        if ((Test-Path -LiteralPath $path -PathType Leaf) -and $files.Add($name)) {
            & $objdump -p $path | ForEach-Object {
                if ($_ -match '^\s*DLL Name:\s*([-\w.]+\.dll)\s*$') { $remaining.Enqueue($Matches[1]) }
            }
            if ($LASTEXITCODE) { throw "Unable to read dependencies from $path." }
        }
    }
    foreach ($name in $files) {
        Copy-Item -LiteralPath (Join-Path $ffmpegBin $name) -Destination $mediaRuntime -Force
    }

    $condaEnvironment = Split-Path (Split-Path $ffmpegBin)
    $licenseRoot = Join-Path $mediaRuntime 'licenses'
    New-Item -ItemType Directory -Path $licenseRoot -Force | Out-Null
    $origins = foreach ($recordPath in Get-ChildItem -LiteralPath (Join-Path $condaEnvironment 'conda-meta') -Filter '*.json' -File) {
        $record = Get-Content -Raw -LiteralPath $recordPath.FullName | ConvertFrom-Json
        $matching = $record.files | Where-Object { $_ -like 'Library/bin/*' -and $files.Contains([IO.Path]::GetFileName($_)) }
        if (-not $matching) { continue }
        $pkgName = "$($record.name)-$($record.version)-$($record.build)"
        $localPackage = Join-Path $CondaPackageCache $pkgName
        $licenses = Join-Path $localPackage 'info/licenses'
        if (Test-Path -LiteralPath $licenses) {
            Copy-Item -LiteralPath $licenses -Destination (Join-Path $licenseRoot $pkgName) -Recurse
        }
        $about = Join-Path $localPackage 'info/about.json'
        if (Test-Path -LiteralPath $about) {
            Copy-Item -LiteralPath $about -Destination (Join-Path $licenseRoot "$pkgName.about.json")
        }
        $recipe = Join-Path $localPackage 'info/recipe/meta.yaml'
        if (Test-Path -LiteralPath $recipe) {
            Copy-Item -LiteralPath $recipe -Destination (Join-Path $licenseRoot "$pkgName.recipe.yaml")
        }
        "$pkgName : $($record.license) : $($record.url)"
    }
    $origins | Set-Content -LiteralPath (Join-Path $mediaRuntime 'SOURCE.txt') -Encoding UTF8
}
else {
    foreach ($name in $inputs) {
        Copy-Item -LiteralPath (Join-Path $ffmpegBin $name) -Destination $mediaRuntime -Force
    }
    Get-ChildItem -LiteralPath $ffmpegBin -File | Where-Object {
        $_.Extension -eq '.dll' -or $_.Name -match '^(LICENSE|COPYING|SOURCE)([.-]|$)'
    } | Copy-Item -Destination $mediaRuntime -Force
    $providedLicenses = Join-Path $ffmpegBin 'licenses'
    if (Test-Path -LiteralPath $providedLicenses -PathType Container) {
        Copy-Item -LiteralPath $providedLicenses -Destination (Join-Path $mediaRuntime 'licenses') -Recurse
    }
}

# Verify that the copied tool works without the source environment on PATH.
$oldPath = $env:Path
try {
    $env:Path = "$env:SystemRoot\System32;$env:SystemRoot"
    foreach ($name in $inputs) {
        & (Join-Path $mediaRuntime $name) -version | Select-Object -First 1
        if ($LASTEXITCODE) { throw "$name cannot run with the files packaged in ffmpeg/." }
    }
}
finally { $env:Path = $oldPath }

& dotnet publish (Join-Path $root 'src/M3u8ToMp4.App/M3u8ToMp4.App.csproj') `
    -c Release -r win-x64 --self-contained true -o $publish `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:EnableSingleFileAnalyzer=false -p:DebugType=embedded `
    "-p:FFmpegContentDirectory=$mediaRuntime"
if ($LASTEXITCODE) { throw "dotnet publish failed (exit $LASTEXITCODE)." }
$exe = Join-Path $publish 'M3u8ToMp4.App.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf) -or @(Get-ChildItem -LiteralPath $publish -Force).Count -ne 1) {
    throw 'The publish directory does not contain exactly one EXE.'
}

Copy-Item -LiteralPath $exe -Destination (Join-Path $target 'M3U8-to-MP4.exe') -Force
Write-Output "Executable: $(Join-Path $target 'M3U8-to-MP4.exe')"
Write-Output "Staging files: $work"
