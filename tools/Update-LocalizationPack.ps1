#Requires -Version 7.0
<#
读取构建配置，从原版重建文字、字体、场景及图集，再审查、合包和校验。
所有输入输出都由固定文件决定：
  tools/config/atlas/activity-atlas-labels.json      图集与文字规则（固定清单）
  tools/config/atlas/activity-atlas-pixels.json      原图像素基线
  tools/config/windows-localization-files.json 组合包资源清单
先在独立目录生成候选包；技术校验失败时保留当前包。
#>
param(
    [string] $GameRoot,
    [string] $ConfigPath = (Join-Path $PSScriptRoot 'config/windows-localization-build.json'),
    [string] $OutputPack,
    [string] $ImageReport,
    [string[]] $ApproveImage = @(),
    [switch] $AutoImages,
    [string[]] $ImageAtlas = @(),
    [string] $ImageInventory,
    [switch] $Apply,
    [switch] $Discover,
    [switch] $ReviewOnly
)

$ErrorActionPreference = 'Stop'

$project = Split-Path -Parent $PSScriptRoot
$workspace = (& (Join-Path $PSScriptRoot 'Resolve-Storage.ps1')).Workspace
$config = Get-Content -Raw -LiteralPath $ConfigPath | ConvertFrom-Json -AsHashtable
if ($config.format -ne 'dnfm-windows-localization-build-v1') { throw 'Unsupported localization build configuration.' }
foreach ($key in @('shifengArchive','translationMemory','atlasRules','atlasSourceBaseline','atlasVisualBaseline','prefabBaseline','dnfStringRules','installCatalog','outputPack')) {
    if ([string]::IsNullOrWhiteSpace($config[$key])) { throw "Missing build configuration value: $key" }
    $base = if ($config[$key] -match '^(local|output)[\\/]') { $workspace } else { $project }
    $config[$key] = [IO.Path]::GetFullPath($config[$key], $base)
}
if (-not $GameRoot) { $GameRoot = $config.gameRoot }
$GameRoot = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$rulesPath = $config.atlasRules
$sourceBaseline = $config.atlasSourceBaseline
$catalogPath = $config.installCatalog
$catalogHash = (Get-FileHash -LiteralPath $catalogPath -Algorithm SHA256).Hash
$catalog = @(Get-Content -Raw -LiteralPath $catalogPath | ConvertFrom-Json)
$catalogByName = @{}
foreach ($entry in $catalog) { $catalogByName[$entry.Name] = $entry }
if ($ReviewOnly -and $Apply) { throw 'Choose review only or apply.' }
if ($Apply -and $catalogPath -ne (Join-Path $PSScriptRoot 'config/windows-localization-files.json')) {
    throw 'Apply requires the shared install catalog.'
}
$pipeline = Join-Path $workspace ('output\pipeline-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
Write-Host "Build artifacts: $pipeline"
$buildRoot = Join-Path $pipeline 'build-root'
$atlasOut = Join-Path $pipeline 'atlas'
$reviewOut = Join-Path $pipeline 'review'
$visualBaseline = $config.atlasVisualBaseline
$packPath = if ($OutputPack) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPack) } else { $config.outputPack }
if (-not $packPath.EndsWith('.zip', [StringComparison]::OrdinalIgnoreCase)) { throw 'Expected an output ZIP path.' }
if ([IO.Path]::GetDirectoryName($packPath).StartsWith($GameRoot.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or
    [IO.Path]::GetDirectoryName($packPath).Equals($GameRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Keep the output ZIP outside the game directory.'
}

if ($AutoImages) {
    if ($ImageReport -or $ApproveImage.Count) { throw 'Choose automatic scanning or existing preview approval.' }
    $null = [IO.Directory]::CreateDirectory($pipeline)
    $scanOut = Join-Path $pipeline 'image-scan'
    $scanArgs = @((Join-Path $PSScriptRoot 'Scan-ActivityAtlasText.py'), $GameRoot, $scanOut,
        '--propose', (Join-Path $PSScriptRoot 'config/text/image-ui-glossary.json'),
        '--translation-memory', $config.translationMemory)
    foreach ($atlas in $ImageAtlas) { $scanArgs += @('--atlas', $atlas) }
    if ($ImageInventory) { $scanArgs += @('--inventory', (Resolve-Path -LiteralPath $ImageInventory).Path) }
    uv run --python 3.12 --with UnityPy==1.25.4 --with Pillow==13.0.0 python @scanArgs
    if ($LASTEXITCODE -ne 0) { throw 'Automatic image scan failed.' }
    $ImageReport = Join-Path $scanOut 'image-localization.json'
} elseif ($ImageAtlas.Count -or $ImageInventory) {
    throw '-ImageAtlas and -ImageInventory require -AutoImages.'
}

if ($ImageReport -or $ApproveImage.Count) {
    if (-not $ImageReport -or (-not $AutoImages -and -not $ApproveImage.Count)) {
        throw 'Provide both -ImageReport and one or more -ApproveImage atlas/sprite names.'
    }
    $null = [IO.Directory]::CreateDirectory($pipeline)
    $approved = Join-Path $pipeline 'approved-images'
    $approvalArgs = @((Join-Path $PSScriptRoot 'image_localization.py'),
        (Resolve-Path -LiteralPath $ImageReport).Path, $approved,
        '--rules', $rulesPath, '--baseline', $sourceBaseline)
    if ($AutoImages) {
        $approvalArgs += '--auto'
    } else {
        foreach ($image in $ApproveImage) { $approvalArgs += @('--approve', $image) }
    }
    uv run --python 3.12 --with Pillow==13.0.0 python @approvalArgs
    if ($LASTEXITCODE -ne 0) { throw 'Image preview approval failed.' }
    $rulesPath = Join-Path $approved 'rules.json'
    $sourceBaseline = Join-Path $approved 'source-baseline.json'
}

$rules = Get-Content -Raw -LiteralPath $rulesPath | ConvertFrom-Json
$atlasNames = @($rules.PSObject.Properties.Name)
$names = @(($catalog | Where-Object Source -ne 'atlas').Name) + $atlasNames
foreach ($name in $names) {
    if ([IO.Path]::GetFileName($name) -ne $name) { throw "Unexpected resource name: $name" }
    $entry = $catalogByName[$name]
    $directory = if ($null -ne $entry) { $entry.Directory } else { 'DNFM_Data\StreamingAssets\bundles' }
    $source = Join-Path (Join-Path $GameRoot $directory) $name
    if (-not (Test-Path -LiteralPath $source -PathType Leaf) -or
        ($null -ne $entry -and (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $entry.Original)) {
        throw "No verified unmodified input in the game directory: $source"
    }
    $destination = Join-Path $buildRoot $directory
    $null = [IO.Directory]::CreateDirectory($destination)
    Copy-Item -LiteralPath $source -Destination (Join-Path $destination $name)
}
Write-Host ("[1/6] stock resources: {0}; art atlases: {1}" -f $names.Count, $atlasNames.Count)

& (Join-Path $PSScriptRoot 'Build-LocalizationCore.ps1') -Config $config -Game $GameRoot -Original $buildRoot -Work $pipeline

uv run --python 3.12 --with UnityPy==1.25.4 --with Pillow==13.0.0 --with etcpak==0.9.15 python (Join-Path $PSScriptRoot 'Build-ActivityAtlases.py') $buildRoot $atlasOut --rules $rulesPath --baseline $sourceBaseline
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

$manifest = Get-Content -Raw -LiteralPath (Join-Path $atlasOut 'activity-atlases.json') | ConvertFrom-Json
function Set-GeneratedHash($entry, [string] $hash) {
    if ($entry.Patched -ne $hash) {
        $entry.LegacyPatched = @(@($entry.LegacyPatched) + $entry.Patched |
            Where-Object { $_ -ne $hash -and $_ -ne $entry.Original } | Select-Object -Unique)
        $entry.Patched = $hash
    }
}

$baseDir = Join-Path $pipeline 'base'
$sceneDir = Join-Path $pipeline 'scene'
$list = [Collections.Generic.List[object]]::new()
foreach ($entry in $catalog) {
    if ($entry.Source -in @('base','scene')) {
        $directory = if ($entry.Source -eq 'base') { $baseDir } else { $sceneDir }
        Set-GeneratedHash $entry (Get-FileHash -LiteralPath (Join-Path $directory $entry.Name) -Algorithm SHA256).Hash
    }
    if ($entry.Source -ne 'atlas' -or $atlasNames -contains $entry.Name) { $list.Add($entry) }
}
foreach ($name in $atlasNames) {
    $value = $manifest.$name
    if ($null -eq $value) { throw "Atlas missing from build manifest: $name" }
    $entry = $list | Where-Object { $_.Name -eq $name } | Select-Object -First 1
    if ($entry) {
        if ($entry.Original -ne $value.originalSha256) { throw "Atlas original changed without review: $name" }
        Set-GeneratedHash $entry $value.patchedSha256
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

$baseZip = Join-Path $pipeline 'base.zip'
Compress-Archive -LiteralPath (Get-ChildItem $baseDir -File).FullName -DestinationPath $baseZip
$merged = Join-Path $pipeline 'windows-localization-ui-labels.zip'
if (Test-Path -LiteralPath $merged) { Remove-Item -LiteralPath $merged -Force }
pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Merge-WindowsActivityPack.ps1') -BasePath $baseZip -AtlasDirectory $atlasOut -SceneDirectory $sceneDir -OutputPath $merged -CatalogPath $stagedCatalog
if ($LASTEXITCODE -ne 0) { throw 'Pack merge failed.' }
Write-Host '[5/6] pack merged'

$knownPreserved = @(foreach ($name in $atlasNames) {
    $ruleSet = $rules.$name
    foreach ($entry in $ruleSet[1]) {
        if ($entry[2] -eq 'preserve') {
            [pscustomobject]@{atlas=$name;sprite=($ruleSet[0] + $entry[0]);text=$entry[1]}
        }
    }
})
ConvertTo-Json -InputObject $knownPreserved -Depth 4 | Set-Content -LiteralPath (Join-Path $pipeline 'preserved-art.json') -Encoding UTF8

if ($Discover) {
    $ocrOut = Join-Path $pipeline 'ocr'
    if (Test-Path -LiteralPath $ocrOut) { Remove-Item -LiteralPath $ocrOut -Recurse -Force }
    $ocrArgs = @()
    foreach ($name in $atlasNames) { $ocrArgs += @('--atlas', $name) }
    uv run --python 3.12 --with UnityPy==1.25.4 --with Pillow==13.0.0 python (Join-Path $PSScriptRoot 'Scan-ActivityAtlasText.py') $buildRoot $ocrOut @ocrArgs
    if ($LASTEXITCODE -ne 0) { throw 'OCR discovery failed.' }
    $ocr = Get-Content -Raw -LiteralPath (Join-Path $ocrOut 'activity-ocr.json') | ConvertFrom-Json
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

$publishLock = [IO.File]::Open((Join-Path $workspace 'output\publish.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if ((Get-FileHash -LiteralPath $catalogPath -Algorithm SHA256).Hash -ne $catalogHash) {
        throw 'The install catalog changed during the build. Rebuild from the current catalog.'
    }
    $catalogBefore = Join-Path $pipeline 'previous-catalog.json'
    $packBefore = Join-Path $pipeline 'previous-pack.zip'
    $publishFile = Join-Path $PSScriptRoot 'Publish-BuildFile.ps1'
    & $publishFile -Source $stagedCatalog -Destination $catalogPath -Replace -Backup $catalogBefore
    try {
        if ([IO.File]::Exists($packPath)) {
            & $publishFile -Source $merged -Destination $packPath -Replace -Backup $packBefore
        } else {
            & $publishFile -Source $merged -Destination $packPath
        }
    } catch {
        & $publishFile -Source $catalogBefore -Destination $catalogPath -Replace
        throw
    }
} finally {
    $publishLock.Dispose()
}

if ($Apply) {
    if (@(Get-Process -Name 'DNFM', 'NGM64' -ErrorAction SilentlyContinue).Count -gt 0) {
        Write-Host 'Game is running; skipping install. Restart and let the watcher apply it.'
    } else {
        & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Test-EquipmentPatch.ps1') -GameRoot $GameRoot -ArchivePath $packPath -Action Install
        if ($LASTEXITCODE -ne 0) { throw 'Install failed.' }
        Write-Host 'Installed.'
    }
}
