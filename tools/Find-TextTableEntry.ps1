#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $Needle,
    [string] $GameRoot,
    [string] $OriginalRoot,
    [int] $Limit = 40
)

$ErrorActionPreference = 'Stop'

$game = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$scriptRoot = Join-Path $game 'DNFM_Data\StreamingAssets\script'
if (-not $OriginalRoot) { $OriginalRoot = $scriptRoot }
$metadata = Join-Path $game 'DNFM_Data/il2cpp_data/Metadata/global-metadata.dat'
$assembly = Join-Path $game 'GameAssembly.dll'

if (-not ('TextSearch' -as [type])) {
    Add-Type -Path @(
        (Join-Path $PSScriptRoot 'ScriptBlockReader.cs')
        (Join-Path $PSScriptRoot 'StrTable.cs')
        (Join-Path $PSScriptRoot 'TextSearch.cs')
    )
}

$count = 0
foreach ($line in [TextSearch]::Find($OriginalRoot, $scriptRoot, $metadata, $assembly, $Needle)) {
    $line
    $count++
    if ($count -ge $Limit) { break }
}
Write-Host "matches: $count"
