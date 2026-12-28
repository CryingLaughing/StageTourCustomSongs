param(
    [Parameter(Mandatory)]
    [string]$GameRoot,
    [string]$OutputPath = (Join-Path $PSScriptRoot 'CustomSongs.dll')
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $GameRoot).Path
$runtime = Join-Path $root 'dotnet'
$core = Join-Path $root 'BepInEx/core'
$interop = Join-Path $root 'BepInEx/interop'

$sdk = & dotnet --list-sdks | Select-Object -Last 1
if ($sdk -notmatch '^(\S+)\s+\[(.+)\]$') {
    throw 'Install a .NET SDK with support for C# 11 or later.'
}
$compiler = Join-Path (Join-Path $Matches[2] $Matches[1]) 'Roslyn/bincore/csc.dll'

$references = @()
foreach ($name in @(
    'System.Private.CoreLib.dll', 'System.Runtime.dll', 'netstandard.dll',
    'System.Collections.dll', 'System.Collections.Concurrent.dll', 'System.Linq.dll',
    'System.Text.Json.dll', 'System.Text.RegularExpressions.dll', 'System.Memory.dll',
    'System.Runtime.InteropServices.dll', 'System.IO.FileSystem.dll', 'System.IO.Compression.dll', 'System.Threading.dll',
    'System.Numerics.Vectors.dll', 'System.IO.MemoryMappedFiles.dll',
    'System.Runtime.Numerics.dll', 'System.Buffers.dll', 'System.Text.Encoding.CodePages.dll', 'System.Text.Encodings.Web.dll', 'System.ComponentModel.Primitives.dll', 'System.Threading.Tasks.Parallel.dll',
    'System.Security.Cryptography.Algorithms.dll', 'System.Security.Cryptography.Primitives.dll'
)) {
    $references += '/r:' + (Resolve-Path -LiteralPath (Join-Path $runtime $name)).Path
}
foreach ($name in @('BepInEx.Core.dll', 'BepInEx.Unity.IL2CPP.dll', '0Harmony.dll', 'Il2CppInterop.Runtime.dll', 'MonoMod.RuntimeDetour.dll')) {
    $references += '/r:' + (Resolve-Path -LiteralPath (Join-Path $core $name)).Path
}
foreach ($name in @(
    'RebirthClient.Common.dll', 'RebirthClient.Scenes.dll', 'RebirthClient.Venues.dll', 'RebirthCommon.Package.dll',
    'UnityEngine.CoreModule.dll', 'UnityEngine.UIModule.dll', 'UnityEngine.TextRenderingModule.dll',
    'UnityEngine.TextCoreFontEngineModule.dll',
    'EliteSDF.dll', 'UnityEngine.UI.dll', 'Unity.TextMeshPro.dll', 'Unity.InputSystem.dll', 'Gilzoide.FlexUi.dll',
    'UniTask.dll', 'Il2Cppmscorlib.dll', 'Il2CppSystem.Core.dll', 'Il2CppSystem.Text.Json.dll', 'FMODUnity.dll'
)) {
    $references += '/r:' + (Resolve-Path -LiteralPath (Join-Path $interop $name)).Path
}

$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | ForEach-Object FullName)
$sources += @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'Scanner') -Filter '*.cs' -File | ForEach-Object FullName)
$dictionary = Join-Path (Split-Path -Parent $PSScriptRoot) 'dict'
$sources += Join-Path $dictionary 'LipDictionary.cs'
$resources = @(
    '/resource:' + (Join-Path $dictionary 'Pronunciation.bin') + ',StageTourCustomSongs.Pronunciation'
    '/resource:' + (Join-Path $dictionary 'CMUdict-LICENSE.txt') + ',StageTourCustomSongs.CMUdict-LICENSE.txt'
)
& dotnet $compiler /nologo /noconfig /nostdlib /deterministic /optimize+ /langversion:11 /target:library /unsafe ('/out:' + $destination) @references @resources @sources
if ($LASTEXITCODE -ne 0) {
    throw 'The custom-song runtime could not be compiled.'
}
Write-Output "Built $destination"
