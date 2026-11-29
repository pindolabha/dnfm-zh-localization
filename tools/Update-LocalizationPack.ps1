#Requires -Version 7.0
<#
固定流水线：图集清单 -> 构建 -> 程序审查（字号/溢出）-> 更新清单 -> 合并 -> 校验 -> 可选安装。
所有输入输出都由固定文件决定：
  tools/activity-atlas-labels.json      图集与文字规则（固定清单）
  tools/activity-atlas-pixels.json      原图像素基线
  tools/windows-localization-files.json 组合包资源清单
  backups/<版本>/                       原版资源
先在独立目录生成候选包；技术校验失败时保留当前包。
#>
param(
    [string] $GameRoot = 'D:\DNFM',
    [string] $BackupRoot = (Join-Path (Split-Path -Parent $PSScriptRoot) 'backups\905A3A3BC64C-D17DE83B0C9B'),
    [switch] $Apply,
    [switch] $Discover,
    [switch] $ReviewOnly
)

$ErrorActionPreference = 'Stop'

$project = Split-Path -Parent $PSScriptRoot
$rulesPath = Join-Path $PSScriptRoot 'activity-atlas-labels.json'
$catalogPath = Join-Path $PSScriptRoot 'windows-localization-files.json'
if ($ReviewOnly -and $Apply) { throw 'Choose review only or apply.' }
$pipeline = Join-Path $project ('output\pipeline-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
Write-Host "Build artifacts: $pipeline"
$buildRoot = Join-Path $pipeline 'build-root'
$atlasOut = Join-Path $pipeline 'atlas'
$reviewOut = Join-Path $pipeline 'review'
$visualBaseline = Join-Path $PSScriptRoot 'activity-atlas-visual-baseline.json'
$packPath = Join-Path $project 'output\windows-localization-ui-labels.zip'

New-Item -ItemType Directory -Path (Join-Path $buildRoot 'DNFM_Data\StreamingAssets\bundles') -Force | Out-Null

$rules = Get-Content -Raw -LiteralPath $rulesPath | ConvertFrom-Json
$atlasNames = @($rules.PSObject.Properties.Name)
$gameBundles = Join-Path $GameRoot 'DNFM_Data\StreamingAssets\bundles'
$missing = @()
foreach ($name in $atlasNames) {
    $source = Join-Path $BackupRoot $name
    if (-not (Test-Path -LiteralPath $source)) { $source = Join-Path $gameBundles $name }
    if (-not (Test-Path -LiteralPath $source)) { $missing += $name; continue }
    Copy-Item -LiteralPath $source -Destination (Join-Path $buildRoot "DNFM_Data\StreamingAssets\bundles\$name")
}
if ($missing.Count -gt 0) { throw ("Missing source atlases: " + ($missing -join ', ')) }
Write-Host ("[1/6] sources: {0} atlases" -f $atlasNames.Count)

uv run --python 3.12 --with UnityPy==1.25.4 --with Pillow==13.0.0 --with etcpak==0.9.15 python (Join-Path $PSScriptRoot 'Build-ActivityAtlases.py') $buildRoot $atlasOut
if ($LASTEXITCODE -ne 0) { throw 'Atlas build failed.' }
Write-Host '[2/6] atlas build ok'

uv run --python 3.12 --with UnityPy==1.25.4 --with Pillow==13.0.0 python (Join-Path $PSScriptRoot 'Review-AtlasText.py') $buildRoot $atlasOut $rulesPath $reviewOut --visual-baseline $visualBaseline --previous-pack $packPath
if ($LASTEXITCODE -ne 0) { throw 'Atlas review failed.' }
$report = @(Get-Content -Raw -LiteralPath (Join-Path $reviewOut 'atlas-text-review.json') | ConvertFrom-Json)
$pending = @($report | Where-Object visual_status -eq 'approval_required')
Write-Host ("[3/6] technical review ok ({0} sprites), {1} changed outputs pending visual review" -f $report.Count, $pending.Count)
if ($pending.Count -gt 0 -and -not $ReviewOnly) {
    throw "Visual review required before publishing. See $reviewOut"
}

$catalogHash = (Get-FileHash -LiteralPath $catalogPath -Algorithm SHA256).Hash
$catalog = @(Get-Content -Raw -LiteralPath $catalogPath | ConvertFrom-Json)
$manifest = Get-Content -Raw -LiteralPath (Join-Path $atlasOut 'activity-atlases.json') | ConvertFrom-Json
$list = [Collections.Generic.List[object]]::new()
foreach ($entry in $catalog) {
    if ($entry.Source -ne 'atlas' -or $atlasNames -contains $entry.Name) { $list.Add($entry) }
}
foreach ($name in $atlasNames) {
    $value = $manifest.$name
    if ($null -eq $value) { throw "Atlas missing from build manifest: $name" }
    $entry = $list | Where-Object { $_.Name -eq $name } | Select-Object -First 1
    if ($entry) {
        if ($entry.Original -ne $value.originalSha256) { throw "Atlas original changed without review: $name" }
        if ($entry.Patched -ne $value.patchedSha256) {
            $entry.LegacyPatched = @(@($entry.LegacyPatched) + $entry.Patched |
                Where-Object { $_ -ne $value.patchedSha256 -and $_ -ne $entry.Original } | Select-Object -Unique)
            $entry.Patched = $value.patchedSha256
        }
    } else {
        $list.Add([pscustomobject]@{
            Name = $name
            Directory = 'DNFM_Data\StreamingAssets\bundles'
            Source = 'atlas'
            Original = $value.originalSha256
            Patched = $value.patchedSha256
            LegacyPatched = @()
        })
    }
}
$stagedCatalog = Join-Path $pipeline 'windows-localization-files.json'
ConvertTo-Json -InputObject @($list.ToArray()) -Depth 6 | Set-Content -LiteralPath $stagedCatalog -Encoding UTF8
Write-Host ("[4/6] catalog: {0} files" -f $list.Count)

Add-Type -AssemblyName System.IO.Compression.FileSystem
$baseDir = Join-Path $pipeline 'base'
$sceneDir = Join-Path $pipeline 'scene'
foreach ($directory in @($baseDir, $sceneDir)) {
    if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Recurse -Force }
    New-Item -ItemType Directory -Path $directory | Out-Null
}
$zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $packPath).Path)
try {
    foreach ($entry in $list) {
        if ($entry.Source -eq 'base') {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($entry.Name), (Join-Path $baseDir $entry.Name), $true)
        } elseif ($entry.Source -eq 'scene') {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($entry.Name), (Join-Path $sceneDir $entry.Name), $true)
        }
    }
} finally { $zip.Dispose() }
$baseZip = Join-Path $pipeline 'base.zip'
if (Test-Path -LiteralPath $baseZip) { Remove-Item -LiteralPath $baseZip -Force }
Compress-Archive -LiteralPath (Get-ChildItem $baseDir -File).FullName -DestinationPath $baseZip
$merged = Join-Path $pipeline 'windows-localization-ui-labels.zip'
if (Test-Path -LiteralPath $merged) { Remove-Item -LiteralPath $merged -Force }
pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Merge-WindowsActivityPack.ps1') -BasePath $baseZip -AtlasDirectory $atlasOut -SceneDirectory $sceneDir -OutputPath $merged -CatalogPath $stagedCatalog
if ($LASTEXITCODE -ne 0) { throw 'Pack merge failed.' }
Write-Host '[5/6] pack merged'

if ($Discover) {
    $ocrOut = Join-Path $pipeline 'ocr'
    if (Test-Path -LiteralPath $ocrOut) { Remove-Item -LiteralPath $ocrOut -Recurse -Force }
    $ocrArgs = @()
    foreach ($name in $atlasNames) { $ocrArgs += @('--atlas', $name) }
    uv run --python 3.12 --with UnityPy==1.25.4 --with Pillow==13.0.0 python (Join-Path $PSScriptRoot 'Scan-ActivityAtlasText.py') $buildRoot $ocrOut @ocrArgs
    if ($LASTEXITCODE -ne 0) { throw 'OCR discovery failed.' }
    $ocr = Get-Content -Raw -LiteralPath (Join-Path $ocrOut 'activity-ocr.json') | ConvertFrom-Json
    $knownPreserved = @(foreach ($name in $atlasNames) {
        $ruleSet = $rules.$name
        foreach ($entry in $ruleSet[1]) {
            if ($entry[2] -eq 'preserve') {
                [pscustomobject]@{atlas=$name;sprite=($ruleSet[0] + $entry[0]);text=$entry[1]}
            }
        }
    })
    ConvertTo-Json -InputObject $knownPreserved -Depth 4 | Set-Content -LiteralPath (Join-Path $pipeline 'preserved-art.json') -Encoding UTF8
    $uncovered = 0
    foreach ($row in @($ocr.sprites)) {
        if ($row.status -ne 'korean') { continue }
        $rulesForAtlas = $rules.$($row.atlas)
        $prefix = $rulesForAtlas[0]
        if (@($rulesForAtlas[1] | Where-Object { $prefix + $_[0] -eq $row.sprite }).Count -eq 0) {
            Write-Host ("UNCOVERED {0} :: {1}" -f $row.atlas, $row.sprite)
            $uncovered++
        }
    }
    $residualOut = Join-Path $pipeline 'ocr-repacked'
    uv run --python 3.12 --with UnityPy==1.25.4 --with Pillow==13.0.0 python (Join-Path $PSScriptRoot 'Scan-ActivityAtlasText.py') $buildRoot $residualOut --bundles-directory $atlasOut @ocrArgs
    if ($LASTEXITCODE -ne 0) { throw 'OCR scan of rebuilt atlases failed.' }
    Write-Host ("[discover] uncovered original sprites: {0}, preserved art rules: {1}" -f $uncovered, $knownPreserved.Count)
    Write-Host ("[discover] OCR candidates from actual repacked images: {0}" -f $residualOut)
}

$check = [IO.Compression.ZipFile]::OpenRead($merged)
$bad = 0
try {
    foreach ($entry in $list) {
        $item = $check.GetEntry($entry.Name)
        if ($null -eq $item) { Write-Host ("MISSING {0}" -f $entry.Name); $bad++; continue }
        $stream = $item.Open()
        try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) } finally { $stream.Dispose() }
        if ($hash -ne $entry.Patched) { Write-Host ("MISMATCH {0}" -f $entry.Name); $bad++ }
    }
} finally { $check.Dispose() }
if ($bad -ne 0) { throw 'Pack hash verification failed.' }
Write-Host ("[6/6] candidate pack verified: {0} files" -f $list.Count)
if ($ReviewOnly) {
    Write-Host "Candidate ZIP: $merged"
    return
}

$publishLock = [IO.File]::Open((Join-Path $project 'output\publish.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if ((Get-FileHash -LiteralPath $catalogPath -Algorithm SHA256).Hash -ne $catalogHash) {
        throw 'The install catalog changed during the build. Rebuild from the current catalog.'
    }
    $catalogBefore = Join-Path $pipeline 'previous-catalog.json'
    $packBefore = Join-Path $pipeline 'previous-pack.zip'
    [IO.File]::Replace($stagedCatalog, $catalogPath, $catalogBefore)
    try {
        [IO.File]::Replace($merged, $packPath, $packBefore)
    } catch {
        [IO.File]::Replace($catalogBefore, $catalogPath, [System.Management.Automation.Language.NullString]::Value)
        throw
    }
} finally {
    $publishLock.Dispose()
}

if ($Apply) {
    if (@(Get-Process -Name 'DNFM', 'NGM64' -ErrorAction SilentlyContinue).Count -gt 0) {
        Write-Host 'Game is running; skipping install. Restart and let the watcher apply it.'
    } else {
        & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Test-EquipmentPatch.ps1') -GameRoot $GameRoot -Action Install
        if ($LASTEXITCODE -ne 0) { throw 'Install failed.' }
        Write-Host 'Installed.'
    }
}
