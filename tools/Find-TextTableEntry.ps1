#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $Needle,
    [string] $GameRoot = 'D:\DNFM',
    [string] $OriginalRoot = (Join-Path (Split-Path -Parent $PSScriptRoot) 'backups\905A3A3BC64C-D17DE83B0C9B'),
    [int] $Limit = 40
)

$ErrorActionPreference = 'Stop'

$game = (Resolve-Path -LiteralPath $GameRoot).Path
$scriptRoot = Join-Path $game 'DNFM_Data\StreamingAssets\script'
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
