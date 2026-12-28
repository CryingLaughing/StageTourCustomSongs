param(
    [Parameter(Mandatory)]
    [string]$ArchiveDirectory,
    [string]$BuildDirectory = (Join-Path $PSScriptRoot '..\build\opus'),
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\release\Native\StageTourOpusDecoder.dll')
)

$ErrorActionPreference = 'Stop'
$archives = (Resolve-Path -LiteralPath $ArchiveDirectory).Path
$build = [IO.Path]::GetFullPath($BuildDirectory)
$sources = Join-Path $build 'xiph'
New-Item -ItemType Directory -Path $sources -Force | Out-Null

$releases = [ordered]@{
    'libogg-1.3.6.tar.gz' = '83e6704730683d004d20e21b8f7f55dcb3383cdf84c0daedf30bde175f774638'
    'opus-1.6.1.tar.gz' = '6ffcb593207be92584df15b32466ed64bbec99109f007c82205f0194572411a1'
    'opusfile-0.12.tar.gz' = '118d8601c12dd6a44f52423e68ca9083cc9f2bfe72da7a8c1acb22a80ae3550b'
}

foreach ($release in $releases.GetEnumerator()) {
    $archive = Join-Path $archives $release.Key
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $release.Value) {
        throw "The SHA-256 for $($release.Key) does not match the upstream release."
    }
    & tar.exe -xf $archive -C $sources
    if ($LASTEXITCODE -ne 0) { throw "Could not extract $($release.Key)." }
}

$mp3 = Join-Path $archives 'dr_mp3.h'
if ((Get-FileHash -LiteralPath $mp3 -Algorithm SHA256).Hash -ne 'bd539c0cafee96a73b6075607aa3caae375ca1eda7eeb8479b87b33b16212570') {
    throw 'The SHA-256 for dr_mp3.h does not match the pinned revision.'
}
Copy-Item -LiteralPath $mp3 -Destination $sources -Force

$compilerOutput = Join-Path $build 'cmake'
& cmake -S $PSScriptRoot -B $compilerOutput -G 'Visual Studio 17 2022' -A x64 "-DXIPH_SOURCES=$sources"
if ($LASTEXITCODE -ne 0) { throw 'Could not configure the Opus decoder.' }
& cmake --build $compilerOutput --config Release --target StageTourOpusDecoder -- /m:1 /nr:false
if ($LASTEXITCODE -ne 0) { throw 'Could not build the Opus decoder.' }

$binary = Join-Path $compilerOutput 'Release/StageTourOpusDecoder.dll'
$bytes = [IO.File]::ReadAllBytes($binary)
$binaryText = @(
    [Text.Encoding]::GetEncoding(28591).GetString($bytes)
    [Text.Encoding]::Unicode.GetString($bytes)
    [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1)
)
foreach ($localPath in @($PSScriptRoot, $build, $archives)) {
    foreach ($form in @($localPath.Replace('/', '\'), $localPath.Replace('\', '/'))) {
        foreach ($text in $binaryText) {
            if ($text.IndexOf($form, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw 'The Opus decoder still contains an absolute build path.'
            }
        }
    }
}

$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
Copy-Item -LiteralPath $binary -Destination $destination -Force
Write-Output "Built $destination"
