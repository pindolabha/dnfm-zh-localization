param(
    [Parameter(Mandatory)] [hashtable] $Config,
    [Parameter(Mandatory)] [string] $Game,
    [Parameter(Mandatory)] [string] $Original,
    [Parameter(Mandatory)] [string] $Work
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Checked([string] $Command, [string[]] $Arguments) {
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command failed: $($Arguments -join ' ')" }
}

$baseDir = Join-Path $Work 'base'
$sceneDir = Join-Path $Work 'scene'
$null = New-Item -ItemType Directory -Path $baseDir,$sceneDir

$textZip = Join-Path $Work 'text.zip'
$hud = Join-Path $Work 'font-compatible-hud.json'
Set-Content -LiteralPath $hud -Value '{}' -Encoding UTF8
$textOptions = @{
    GameRoot = $Game
    OriginalScriptRoot = Join-Path $Original 'DNFM_Data\StreamingAssets\script'
    HudOriginalTextPath = $hud
    OutputArchive = $textZip
}
switch ($Config.textSource) {
    'shifeng' { $textOptions.ArchivePath = $Config.shifengArchive }
    'memory' { $textOptions.TranslationMemory = $Config.translationMemory }
    default { throw "Unsupported text source: $($Config.textSource)" }
}
& (Join-Path $PSScriptRoot 'Build-WindowsLocalization.ps1') @textOptions | Out-Host
$reader = [IO.Compression.ZipFile]::OpenRead($textZip)
try {
    foreach ($entry in $reader.Entries) {
        if ($entry.Name -eq 'localization.json') { continue }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $baseDir $entry.Name))
    }
} finally { $reader.Dispose() }

$font = Join-Path $Work 'font.assets'
$sets = Join-Path $Work 'font-sets.assets'
$stockAsset = Join-Path $Original 'DNFM_Data\resources.assets'
$assets = Join-Path $baseDir 'resources.assets'
Invoke-Checked node @((Join-Path $PSScriptRoot 'Build-ShifengFontSample.cjs'), $stockAsset, $Config.shifengArchive, $font)
Invoke-Checked node @((Join-Path $PSScriptRoot 'Build-SetEffectsSample.cjs'), $font, $Config.shifengArchive, $sets)
Invoke-Checked uv @('run', '--python', '3.12', '--with', 'UnityPy==1.25.4', 'python',
    (Join-Path $PSScriptRoot 'Patch-DnfStrAssets.py'), $sets, $assets, $Config.dnfStringRules)

$prefabBuilder = Join-Path $PSScriptRoot 'Build-PrefabLabels.cjs'
$prefabs = Join-Path $Work 'prefabs'
Invoke-Checked node @($prefabBuilder, $Original, $prefabs, $Config.prefabBaseline)
foreach ($file in Get-ChildItem -LiteralPath $prefabs -File -Filter '*.npk') { Copy-Item -LiteralPath $file.FullName -Destination $baseDir }

foreach ($preset in @('activity', 'shop')) {
    $sub = Join-Path $Work ('scene-' + $preset)
    Invoke-Checked node @($prefabBuilder, $Original, $sub, '-', "--$preset")
    foreach ($file in Get-ChildItem -LiteralPath $sub -File -Filter '*.npk') { Copy-Item -LiteralPath $file.FullName -Destination $sceneDir }
}
