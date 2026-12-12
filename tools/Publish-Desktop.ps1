#Requires -Version 7.0
param(
    [string] $PackPath,
    [string] $TranslationMemory,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (!$PackPath) { $PackPath = Join-Path $repo 'output/windows-localization-ui-labels.zip' }
if (!$TranslationMemory) { $TranslationMemory = Join-Path $repo 'local/translation-memory.json' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo 'output/release' }
$PackPath = (Resolve-Path -LiteralPath $PackPath).Path
$TranslationMemory = (Resolve-Path -LiteralPath $TranslationMemory).Path
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$null = New-Item -ItemType Directory -Path $OutputDirectory -Force
$bundlePath = Join-Path $OutputDirectory ('.ui-pack-' + [guid]::NewGuid() + '.zip')
$imageBuild = Join-Path $repo ('output/desktop-image-worker-' + [guid]::NewGuid().ToString('N'))
$rules = Join-Path $PSScriptRoot 'config/atlas/activity-atlas-labels.json'
$pixels = Join-Path $PSScriptRoot 'config/atlas/activity-atlas-pixels.json'
$imageGlossary = Join-Path $PSScriptRoot 'config/text/image-ui-glossary.json'
$eventText = Join-Path $PSScriptRoot 'config/scene/event-window-text.json'
$ocrWorker = Join-Path $PSScriptRoot 'Read-KoreanImageText.ps1'

try {
    $null = New-Item -ItemType Directory -Path $imageBuild
    uv run --python 3.12 --with 'pyinstaller==6.17.0' --with 'UnityPy==1.25.4' --with 'Pillow==13.0.0' --with 'etcpak==0.9.15' pyinstaller `
        --noconfirm --onefile --name DnfmImageBuilder --collect-data UnityPy --collect-data archspec --collect-all etcpak --collect-all fmod_toolkit `
        --distpath $imageBuild --workpath (Join-Path $imageBuild 'obj') --specpath $imageBuild `
        --add-data "${rules}:config/atlas" --add-data "${pixels}:config/atlas" `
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
        '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=false', '-p:DebugType=None', '-p:DebugSymbols=false',
        '-p:NuGetAudit=false', '--ignore-failed-sources',
        "-p:TranslationMemoryFile=$TranslationMemory", "-p:UiPackFile=$bundlePath", "-p:ImageBuilderFile=$imageBuilder"
    )
    dotnet @publish
    if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
    Get-Item -LiteralPath (Join-Path $OutputDirectory 'DnfmLocalization.exe')
} finally {
    if (Test-Path -LiteralPath $bundlePath) { Remove-Item -LiteralPath $bundlePath }
}
