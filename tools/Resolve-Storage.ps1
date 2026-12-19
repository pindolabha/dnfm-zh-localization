#Requires -Version 7.0
# Only private inputs and build products move. Source files stay in the checkout.
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$settings = Join-Path $project 'settings.json'
$root = $null
if (Test-Path -LiteralPath $settings -PathType Leaf) {
    $config = Get-Content -Raw -LiteralPath $settings | ConvertFrom-Json -AsHashtable -NoEnumerate
    if ($config -isnot [System.Collections.IDictionary]) { throw "Expected a JSON object in $settings." }
    $root = $config['storageRoot']
}
if ($null -eq $root) {
    return [pscustomobject]@{ Workspace = $project; Releases = $null; App = $null }
}
if ($root -isnot [string] -or ![IO.Path]::IsPathFullyQualified($root)) {
    throw "storageRoot in $settings must be an absolute path."
}
$root = [IO.Path]::GetFullPath($root)
[pscustomobject]@{
    Workspace = Join-Path $root 'workspace'
    Releases  = Join-Path $root 'releases'
    App       = Join-Path $root 'app'
}
