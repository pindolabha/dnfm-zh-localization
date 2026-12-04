#Requires -Version 7.0
param(
    [string] $GameRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$game = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$assembly = Join-Path $game 'GameAssembly.dll'
$metadata = Join-Path $game 'DNFM_Data/il2cpp_data/Metadata/global-metadata.dat'
$script = Join-Path $game 'DNFM_Data/StreamingAssets/script/script_compressed_kor_1_1_u_p.bytes'
$verified = @(
    @{ Path = $assembly; Sha256 = 'FD9574E4F2A7FAFBDFCEF5E3B45AFEDB2AA59A7F70A1F154061A8AD91FA1D97C' }
    @{ Path = $metadata; Sha256 = 'E95A6D808A133593009628DA366C3F23C27ABF673F7793C65B5FC2C500A43877' }
    @{ Path = $script; Sha256 = 'D17DE83B0C9B2ACC00DAC7BECFE26487B9D65267FE72FF461731DA53245AC237' }
)
foreach ($item in $verified) {
    $actual = (Get-FileHash -LiteralPath $item.Path -Algorithm SHA256).Hash
    if ($actual -ne $item.Sha256) {
        throw "Unsupported DNFM build. File fingerprint differs: $($item.Path)"
    }
}

if (-not ('StrTable' -as [type])) {
    $source = @(
        (Join-Path $PSScriptRoot 'ScriptBlockReader.cs')
        (Join-Path $PSScriptRoot 'StrTable.cs')
        (Join-Path $PSScriptRoot 'AndroidIndexAudit.cs')
        (Join-Path $PSScriptRoot 'WindowsTextSample.cs')
    )
    Add-Type -Path $source
}
[StrTable]::Audit($script, $metadata, $assembly)
