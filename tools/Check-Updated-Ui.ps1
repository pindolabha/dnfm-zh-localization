#Requires -Version 7.0
param([string] $GameRoot)

$ErrorActionPreference = 'Stop'
$game = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$project = Split-Path -Parent $PSScriptRoot
$workspace = (& (Join-Path $PSScriptRoot 'Resolve-Storage.ps1')).Workspace
$baseline = Join-Path $workspace 'local/ui-resources-baseline.json'
if (-not (Test-Path -LiteralPath $baseline -PathType Leaf)) {
    $baseline = Join-Path $project 'docs/baselines/windows-ui-56.5.107.json'
}
$output = [IO.Directory]::CreateDirectory((Join-Path $workspace 'output'))
$report = Join-Path $output.FullName ('ui-resources-' + [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH-mm-ss-fffZ') + '.json')
& node (Join-Path $PSScriptRoot 'Inventory-UiResources.cjs') compare $game $baseline $report
exit $LASTEXITCODE
