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

try {
    $catalog = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'config/windows-localization-files.json') | ConvertFrom-Json
    $source = [IO.Compression.ZipFile]::OpenRead($PackPath)
    try {
        $bundle = [IO.Compression.ZipFile]::Open($bundlePath, 'Create')
        try {
            foreach ($file in $catalog | Where-Object { $_.Name -eq 'resources.assets' -or $_.Name.EndsWith('.npk') }) {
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
        '-p:EnableCompressionInSingleFile=true', '-p:DebugType=None', '-p:DebugSymbols=false',
        '-p:NuGetAudit=false', '--ignore-failed-sources',
        "-p:TranslationMemoryFile=$TranslationMemory", "-p:UiPackFile=$bundlePath"
    )
    dotnet @publish
    if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
    Get-Item -LiteralPath (Join-Path $OutputDirectory 'DnfmLocalization.exe')
} finally {
    if (Test-Path -LiteralPath $bundlePath) { Remove-Item -LiteralPath $bundlePath }
}
