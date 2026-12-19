#Requires -Version 7.0
param(
    [string] $PackPath,
    [string] $TranslationMemory,
    [string] $OutputDirectory,
    [string] $FallbackFont,
    [switch] $MakeArchive,
    [string] $ArchiveDirectory
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$storage = & (Join-Path $PSScriptRoot 'Resolve-Storage.ps1')
$workspace = $storage.Workspace
$outputRoot = Join-Path $workspace 'output'
if (!$PackPath) { $PackPath = Join-Path $outputRoot 'windows-localization-ui-labels.zip' }
if (!$TranslationMemory) { $TranslationMemory = Join-Path $workspace 'local/translation-memory.json' }
if ($ArchiveDirectory -and !$MakeArchive) { throw '-ArchiveDirectory requires -MakeArchive.' }
$imageBuild = Join-Path $outputRoot ('desktop-image-worker-' + [guid]::NewGuid().ToString('N'))
$temporaryApp = $MakeArchive -and !$OutputDirectory
if ($temporaryApp) { $OutputDirectory = Join-Path $imageBuild 'portable' }
elseif (!$OutputDirectory) { $OutputDirectory = Join-Path $outputRoot 'release' }
$PackPath = (Resolve-Path -LiteralPath $PackPath).Path
$TranslationMemory = (Resolve-Path -LiteralPath $TranslationMemory).Path
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ($storage.App -and ($OutputDirectory.TrimEnd('\', '/') -eq $storage.App -or
    $OutputDirectory.StartsWith($storage.App + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase))) {
    throw 'Choose a build directory outside the installed application.'
}
if ($MakeArchive) {
    if (!$ArchiveDirectory) { $ArchiveDirectory = $storage.Releases }
    if (!$ArchiveDirectory) {
        $ArchiveDirectory = if ($temporaryApp) { $outputRoot } else { Split-Path -Parent $OutputDirectory }
    }
    $ArchiveDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArchiveDirectory)
}
if ($MakeArchive -and (Test-Path -LiteralPath $OutputDirectory) -and
    (Get-ChildItem -LiteralPath $OutputDirectory -Force | Select-Object -First 1)) {
    throw 'Choose a fresh output directory for the portable package.'
}
$bundlePath = Join-Path $imageBuild 'ui-pack.zip'
$rules = Join-Path $PSScriptRoot 'config/atlas/activity-atlas-labels.json'
$pixels = Join-Path $PSScriptRoot 'config/atlas/activity-atlas-pixels.json'
$reviewedSprites = Join-Path $PSScriptRoot 'config/atlas/reviewed-sprites.json'
$imageGlossary = Join-Path $PSScriptRoot 'config/text/image-ui-glossary.json'
$lineTerms = Join-Path $PSScriptRoot 'config/text/image-line-terms.json'
$eventText = Join-Path $PSScriptRoot 'config/scene/event-window-text.json'
$ocrWorker = Join-Path $PSScriptRoot 'Read-KoreanImageText.ps1'
$modelName = 'korean_PP-OCRv5_rec_mobile.onnx'
$model = Join-Path $outputRoot "models/$modelName"
$modelHash = 'cd6e2ea50f6943ca7271eb8c56a877a5a90720b7047fe9c41a2e541a25773c9b'
$detectorName = 'ch_PP-OCRv5_det_mobile.onnx'
$detector = Join-Path $outputRoot "models/$detectorName"
$detectorHash = '4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae'
$modelManifest = Join-Path $PSScriptRoot 'config/text/image-model.json'
$titleMemory = Join-Path $PSScriptRoot 'config/text/reviewed-ui.json'
$snapshot = Join-Path $PSScriptRoot 'config/atlas/image-snapshot.json'

$null = [IO.Directory]::CreateDirectory($outputRoot)
$null = New-Item -ItemType Directory -Path $imageBuild
try {
    $null = [IO.Directory]::CreateDirectory($OutputDirectory)
    $expandedFont = Join-Path $imageBuild 'ExpandedHud.ttf'
    if (!$FallbackFont) {
        $candidate = Join-Path ([Environment]::GetFolderPath('Fonts')) 'Noto Sans SC Medium (TrueType).otf'
        if ((Test-Path -LiteralPath $candidate) -and
            (Get-FileHash -LiteralPath $candidate).Hash -eq '9C62CEB174D7529AE4A7F2071F6531991CFADBC2F1897910B48BA951A580AC57') {
            $FallbackFont = $candidate
        }
    }
    if ($FallbackFont) {
        uv run --python 3.12 --with 'fonttools==4.61.1' python (Join-Path $PSScriptRoot 'Build-DesktopFont.py') `
            $PackPath $FallbackFont $expandedFont $TranslationMemory `
            (Join-Path $PSScriptRoot 'config/text/reviewed-ui.json') (Join-Path $PSScriptRoot 'config/text/resource-labels.json') $eventText
        if ($LASTEXITCODE -ne 0) { throw 'UI font verification failed.' }
    } else {
        Write-Warning 'Verified Noto Sans SC Medium not installed. Using the original bundled Chinese glyph set.'
    }
    # Only the publisher downloads the pinned model. The installed application stays offline.
    if (!(Test-Path -LiteralPath $model)) {
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $model)
        $download = Join-Path $imageBuild $modelName
        Invoke-WebRequest "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/$modelName" -OutFile $download
        if ((Get-FileHash -LiteralPath $download).Hash -ne $modelHash) { throw 'Korean model hash mismatch' }
        [IO.File]::Copy($download, $model)
    }
    if ((Get-FileHash -LiteralPath $model).Hash -ne $modelHash) { throw 'Korean model hash mismatch' }
    if (!(Test-Path -LiteralPath $detector)) {
        $download = Join-Path $imageBuild $detectorName
        Invoke-WebRequest "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/det/$detectorName" -OutFile $download
        if ((Get-FileHash -LiteralPath $download).Hash -ne $detectorHash) { throw 'Detector hash mismatch' }
        [IO.File]::Copy($download, $detector)
    }
    if ((Get-FileHash -LiteralPath $detector).Hash -ne $detectorHash) { throw 'Detector hash mismatch' }
    # Keep the large CPU translator next to the desktop program. Embedding it
    # in the one-file worker unpacks a second copy for every scan and retry.
    $mt = Get-Content -LiteralPath $modelManifest -Raw | ConvertFrom-Json -AsHashtable
    $mtSource = Join-Path $outputRoot 'models/translation-model'
    $mtDestination = Join-Path $OutputDirectory 'translation-model'
    $null = [IO.Directory]::CreateDirectory($mtDestination)
    foreach ($entry in $mt.files.GetEnumerator()) {
        $name = $entry.Key
        # Treat the installed model as read-only. A different revision must
        # never cause the publisher to update the running application.
        if ($storage.App) {
            $installed = Join-Path $storage.App 'translation-model' $name
            if ((Test-Path -LiteralPath $installed -PathType Leaf) -and
                (Get-FileHash -LiteralPath $installed).Hash -eq $entry.Value) {
                [IO.File]::Copy($installed, (Join-Path $mtDestination $name), $true)
                continue
            }
        }
        $cached = Join-Path $mtSource $name
        if (!(Test-Path -LiteralPath $cached)) {
            $null = [IO.Directory]::CreateDirectory($mtSource)
            $download = Join-Path $imageBuild "download-$name"
            Invoke-WebRequest "$($mt.url)$($mt.revision)/$name" -OutFile $download -TimeoutSec 900
            if ((Get-FileHash -LiteralPath $download).Hash -ne $entry.Value) { throw "Translation model hash mismatch for $name" }
            [IO.File]::Copy($download, $cached)
        }
        if ((Get-FileHash -LiteralPath $cached).Hash -ne $entry.Value) { throw "Translation model hash mismatch for $name" }
        [IO.File]::Copy($cached, (Join-Path $mtDestination $name), $true)
    }
    uv run --python 3.12 --with 'onnxruntime==1.23.2' --with 'opencv-python-headless==4.11.0.86' `
        python (Join-Path $PSScriptRoot 'Build-ImageNotices.py') $OutputDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Image notices build failed.' }
    $optionalData = @()
    if (Test-Path -LiteralPath $snapshot) { $optionalData += @('--add-data', "${snapshot}:config/atlas") }
    $lookup = Join-Path $imageBuild 'image-terms.sqlite'
    uv run --python 3.12 --with 'UnityPy==1.25.4' --with 'Pillow==13.0.0' `
        python (Join-Path $PSScriptRoot 'Build-DesktopIndex.py') $TranslationMemory $lookup
    if ($LASTEXITCODE -ne 0) { throw 'UI lookup index build failed.' }
    uv run --python 3.12 --with 'pyinstaller==6.17.0' --with 'UnityPy==1.25.4' --with 'Pillow==13.0.0' --with 'etcpak==0.9.15' --with 'onnxruntime==1.23.2' `
        --with 'opencv-python-headless==4.11.0.86' --with 'ctranslate2==4.8.3' --with 'sentencepiece==0.2.1' pyinstaller `
        --noconfirm --onefile --name DnfmImageBuilder --collect-data UnityPy --collect-data archspec --collect-all etcpak --collect-all fmod_toolkit `
        --distpath $imageBuild --workpath (Join-Path $imageBuild 'obj') --specpath $imageBuild `
        --add-data "${model}:." --add-data "${detector}:." --collect-binaries onnxruntime --collect-binaries ctranslate2 `
        --add-data "${modelManifest}:config/text" --add-data "${titleMemory}:config/text" @optionalData `
        --add-data "${lookup}:config/text" `
        --add-data "${lineTerms}:config/text" `
        --add-data "${rules}:config/atlas" --add-data "${pixels}:config/atlas" `
        --add-data "${reviewedSprites}:config/atlas" `
        --add-data "${imageGlossary}:config/text" --add-data "${eventText}:config/scene" --add-data "${ocrWorker}:." (Join-Path $PSScriptRoot 'Build-ActivityAtlases.py')
    if ($LASTEXITCODE -ne 0) { throw 'Image builder packaging failed.' }
    $imageBuilder = Join-Path $imageBuild 'DnfmImageBuilder.exe'

    $catalog = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'config/windows-localization-files.json') | ConvertFrom-Json
    $source = [IO.Compression.ZipFile]::OpenRead($PackPath)
    try {
        $bundle = [IO.Compression.ZipFile]::Open($bundlePath, 'Create')
        try {
            foreach ($file in $catalog | Where-Object {
                $_.Name -eq 'resources.assets' -or ($_.Name.EndsWith('.npk') -and $_.Name -notmatch '^(ui_atlas_|sprite_item_|sprite_ui_)')
            }) {
                $entry = $source.GetEntry($file.Name)
                if (!$entry) { throw "Missing resource in the combined pack: $($file.Name)" }
                $stream = $entry.Open()
                try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
                finally { $stream.Dispose() }
                if ($hash -ne $file.Patched) { throw "Combined pack differs from the install catalog: $($file.Name)" }

                $stream = $entry.Open()
                try {
                    $output = $bundle.CreateEntry($file.Name, 'Optimal').Open()
                    try { $stream.CopyTo($output) } finally { $output.Dispose() }
                } finally { $stream.Dispose() }
            }
        } finally { $bundle.Dispose() }
    } finally { $source.Dispose() }

    $publish = @(
        'publish', (Join-Path $repo 'desktop/DnfmLocalization.csproj'), '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '-o', $OutputDirectory,
        '--artifacts-path', (Join-Path $imageBuild 'dotnet'),
        '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=false', '-p:DebugType=None', '-p:DebugSymbols=false',
        '-p:NuGetAudit=false', '--ignore-failed-sources',
        "-p:TranslationMemoryFile=$TranslationMemory", "-p:UiPackFile=$bundlePath", "-p:ImageBuilderFile=$imageBuilder"
    )
    if (Test-Path -LiteralPath $expandedFont) { $publish += "-p:ExpandedHudFontFile=$expandedFont" }
    dotnet @publish
    if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
    if (!$temporaryApp) { Get-Item -LiteralPath (Join-Path $OutputDirectory 'DnfmLocalization.exe') }
    if ($MakeArchive) {
        # Distribute exactly the reviewed inputs from this build, never a
        # previous installation's overrides, logs or local translations.
        $extras = Join-Path $OutputDirectory 'image-rules'
        $null = New-Item -ItemType Directory -Path $extras
        [IO.File]::Copy($rules, (Join-Path $extras 'activity-atlas-labels.json'))
        [IO.File]::Copy($pixels, (Join-Path $extras 'activity-atlas-pixels.json'))
        [IO.File]::Copy((Join-Path $repo 'docs/windows-quickstart.txt'), (Join-Path $OutputDirectory '使用说明.txt'))
        $files = @('DnfmLocalization.exe', 'IMAGE-NOTICES.txt', '使用说明.txt',
                   'image-rules/activity-atlas-labels.json', 'image-rules/activity-atlas-pixels.json')
        $files += @($mt.files.Keys | ForEach-Object { "translation-model/$_" })
        $expected = @{}
        foreach ($name in $files) {
            $expected[$name] = (Get-FileHash -LiteralPath (Join-Path $OutputDirectory $name)).Hash
        }
        foreach ($entry in $mt.files.GetEnumerator()) {
            if ($expected["translation-model/$($entry.Key)"] -ne $entry.Value) {
                throw "Changed translation model file: $($entry.Key)"
            }
        }
        $version = $expected['DnfmLocalization.exe'].Substring(0, 8)
        $null = [IO.Directory]::CreateDirectory($ArchiveDirectory)
        $target = Join-Path $ArchiveDirectory "DNFM-zh-Windows-x64-$version.zip"
        $stage = Join-Path $imageBuild 'portable.zip'
        $archive = [IO.Compression.ZipFile]::Open($stage, 'Create')
        try {
            foreach ($name in $files) {
                $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $archive, (Join-Path $OutputDirectory $name), $name, [IO.Compression.CompressionLevel]::Fastest)
            }
        } finally { $archive.Dispose() }
        $archive = [IO.Compression.ZipFile]::OpenRead($stage)
        try {
            if ($archive.Entries.Count -ne $files.Count) { throw 'Incomplete desktop ZIP.' }
            foreach ($name in $files) {
                $stream = $archive.GetEntry($name).Open()
                try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
                finally { $stream.Dispose() }
                if ($digest -ne $expected[$name]) { throw "Desktop ZIP differs from build: $name" }
            }
        } finally { $archive.Dispose() }
        & (Join-Path $PSScriptRoot 'Publish-BuildFile.ps1') -Source $stage -Destination $target
        Get-Item -LiteralPath $target
    }
} finally {
    # Remove only the private staging directory created by this invocation.
    $stageDir = Get-Item -Force -LiteralPath $imageBuild -ErrorAction SilentlyContinue
    if ($stageDir -and $stageDir.FullName -eq [IO.Path]::GetFullPath($imageBuild) -and
        $stageDir.Parent.FullName -eq [IO.Path]::GetFullPath($outputRoot) -and
        $stageDir.Name -match '^desktop-image-worker-[0-9a-f]{32}$' -and
        !($stageDir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $stageDir.FullName -Recurse -Force
    }
}
