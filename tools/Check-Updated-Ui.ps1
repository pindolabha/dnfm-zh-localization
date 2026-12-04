#Requires -Version 7.0
param([string] $GameRoot)

$ErrorActionPreference = 'Stop'
$game = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$project = Split-Path -Parent $PSScriptRoot
$baseline = Join-Path $project 'local/ui-resources-baseline.json'
if (-not (Test-Path -LiteralPath $baseline -PathType Leaf)) {
    $baseline = Join-Path $project 'docs/baselines/windows-ui-56.5.107.json'
}
$null = [IO.Directory]::CreateDirectory((Join-Path $project 'output'))
& node (Join-Path $PSScriptRoot 'Inventory-UiResources.cjs') compare $game $baseline
exit $LASTEXITCODE
