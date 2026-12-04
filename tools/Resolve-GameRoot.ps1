#Requires -Version 7.0
param([string] $GameRoot)

$ErrorActionPreference = 'Stop'
$settingsPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'settings.json'

function Find-GameDirectory([string] $Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return }
    $directory = Get-Item -LiteralPath $Path -ErrorAction SilentlyContinue
    if ($directory -is [IO.DirectoryInfo] -and
        (Test-Path -LiteralPath (Join-Path $directory.FullName 'DNFM.exe') -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $directory.FullName 'DNFM_Data') -PathType Container)) {
        $directory.FullName
    }
}

if ($GameRoot) {
    $resolved = Find-GameDirectory $GameRoot
    if (-not $resolved) { throw "Invalid -GameRoot: $GameRoot. Select the directory containing DNFM.exe and DNFM_Data." }
    return $resolved
}

if (Test-Path -LiteralPath $settingsPath) {
    try { $settings = Get-Content -Raw -LiteralPath $settingsPath | ConvertFrom-Json -AsHashtable -NoEnumerate }
    catch { throw "Invalid JSON in ${settingsPath}: $($_.Exception.Message)" }
    if ($settings -isnot [System.Collections.IDictionary]) { throw "Expected a JSON object in $settingsPath." }
    $configured = $settings['gameRoot']
    if ($null -ne $configured -and $configured -isnot [string]) { throw "gameRoot in $settingsPath must be a string or null." }
    if (-not [string]::IsNullOrWhiteSpace($configured)) {
        if (-not [IO.Path]::IsPathFullyQualified($configured)) { throw "gameRoot in $settingsPath must be an absolute path." }
        $resolved = Find-GameDirectory $configured
        if (-not $resolved) { throw "Invalid gameRoot in ${settingsPath}: $configured. Select the directory containing DNFM.exe and DNFM_Data." }
        return $resolved
    }
}

$running = @(Get-Process -Name DNFM -ErrorAction SilentlyContinue | ForEach-Object {
    if ($_.Path) { Find-GameDirectory (Split-Path -Parent $_.Path) }
} | Sort-Object -Unique)
if ($running.Count -eq 1) { return $running[0] }

$locations = @($running)
if ($running.Count -eq 0) {
    $uninstallKeys = @(
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*',
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
    )
    $locations = @(Get-ItemProperty -Path $uninstallKeys -Name InstallLocation -ErrorAction SilentlyContinue |
        ForEach-Object {
            if ($_.InstallLocation -is [string]) { Find-GameDirectory $_.InstallLocation.Trim('" ') }
        })
    $parents = @(Get-PSDrive -PSProvider FileSystem | ForEach-Object { $_.Root }) + @($env:ProgramFiles, ${env:ProgramFiles(x86)})
    foreach ($parent in $parents) {
        if (-not $parent) { continue }
        $locations += Find-GameDirectory (Join-Path $parent 'DNFM')
        $locations += Find-GameDirectory (Join-Path $parent 'DNFM/DNFM')
        $locations += Find-GameDirectory (Join-Path $parent 'Nexon/DNFM')
    }
    $locations = @($locations | Where-Object { $_ } | Sort-Object -Unique)
}

if ($locations.Count -eq 1) { return $locations[0] }
$instruction = "Copy settings.example.json to settings.json and set gameRoot, or pass -GameRoot."
if ($locations.Count -gt 1) { throw "Multiple DNFM installations found: $($locations -join ', '). $instruction" }
throw "The DNFM installation was not found. $instruction"
