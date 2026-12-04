#Requires -Version 7.0
param(
    [string] $GameRoot,

    [Parameter(Mandatory)]
    [string] $ArchivePath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$game = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$windowsPath = Join-Path $game 'DNFM_Data/StreamingAssets/script/script_compressed_kor_sh.bytes'
$archive = (Resolve-Path -LiteralPath $ArchivePath).Path
$known = @(
    @{ Path = $windowsPath; Sha256 = '905A3A3BC64CC5F3BCAF9AB175C788BD7E3135C14F4EE2323D4C3305374EE97F' }
    @{ Path = $archive; Sha256 = 'E4075A606AF5299CBD18F80A12685327CFAB67B4EA8210AE0825F7A6CE39B289' }
)
foreach ($sample in $known) {
    $actual = (Get-FileHash -LiteralPath $sample.Path -Algorithm SHA256).Hash
    if ($actual -ne $sample.Sha256) {
        throw "Unsupported research sample. File fingerprint differs: $($sample.Path)"
    }
}

if (-not ('AndroidIndexAudit' -as [type])) {
    $source = @(
        (Join-Path $PSScriptRoot 'ScriptBlockReader.cs')
        (Join-Path $PSScriptRoot 'StrTable.cs')
        (Join-Path $PSScriptRoot 'AndroidIndexAudit.cs')
        (Join-Path $PSScriptRoot 'WindowsTextSample.cs')
    )
    Add-Type -Path $source
}

$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $entry = $zip.GetEntry('com.nexon.mdnf/f398')
    if ($null -eq $entry) {
        throw 'Archive is missing the f398 index.'
    }

    $stream = $entry.Open()
    $buffer = [IO.MemoryStream]::new()
    try {
        $stream.CopyTo($buffer)
        [AndroidIndexAudit]::Compare([IO.File]::ReadAllBytes($windowsPath), $buffer.ToArray())
    } finally {
        $buffer.Dispose()
        $stream.Dispose()
    }
} finally {
    $zip.Dispose()
}
