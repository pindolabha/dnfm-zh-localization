param(
    [Parameter(Mandatory)] [string] $BasePath,
    [Parameter(Mandatory)] [string] $AtlasDirectory,
    [Parameter(Mandatory)] [string] $SceneDirectory,
    [Parameter(Mandatory)] [string] $OutputPath,
    [string] $CatalogPath = (Join-Path $PSScriptRoot 'config/windows-localization-files.json')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$catalog = Get-Content -Raw -LiteralPath $CatalogPath | ConvertFrom-Json
$base = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $BasePath).Path)
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$temporary = Join-Path (Split-Path -Parent $output) ('.localization-' + [guid]::NewGuid().ToString('N'))
$created = $null
try {
    $created = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
    foreach ($file in $catalog) {
        switch ($file.Source) {
            'base' {
                $entry = $base.GetEntry($file.Name)
                if ($null -eq $entry -or $entry.Length -le 0) {
                    throw "Missing base resource: $($file.Name)"
                }
                $source = $entry.Open()
            }
            'atlas' { $source = [IO.File]::OpenRead((Join-Path $AtlasDirectory $file.Name)) }
            'scene' { $source = [IO.File]::OpenRead((Join-Path $SceneDirectory $file.Name)) }
            default { throw "Unknown resource source: $($file.Source)" }
        }
        try {
            $bytes = [IO.MemoryStream]::new()
            try {
                $source.CopyTo($bytes)
                $bytes.Position = 0
                if ((Get-FileHash -InputStream $bytes -Algorithm SHA256).Hash -ne $file.Patched) {
                    throw "Resource hash mismatch: $($file.Name)"
                }
                $bytes.Position = 0
                $target = $created.CreateEntry($file.Name).Open()
                try { $bytes.CopyTo($target) } finally { $target.Dispose() }
            } finally { $bytes.Dispose() }
        } finally { $source.Dispose() }
    }
    $created.Dispose()
    $created = $null
    [IO.File]::Move($temporary, $output)
    Write-Host "Combined localization pack: $output"
} finally {
    $base.Dispose()
    if ($null -ne $created) { $created.Dispose() }
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
}
