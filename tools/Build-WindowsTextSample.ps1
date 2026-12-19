#Requires -Version 7.0
param(
    [string] $GameRoot,

    [switch] $CharacterSelect,

    [string] $OutputArchive
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$OutputArchive) {
    $workspace = (& (Join-Path $PSScriptRoot 'Resolve-Storage.ps1')).Workspace
    $name = if ($CharacterSelect) { 'windows-character-select-offline.zip' } else { 'windows-inventory-equipment-offline.zip' }
    $OutputArchive = Join-Path $workspace 'output' $name
}

$game = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$assembly = Join-Path $game 'GameAssembly.dll'
$metadata = Join-Path $game 'DNFM_Data/il2cpp_data/Metadata/global-metadata.dat'
$group = Join-Path $game 'DNFM_Data/StreamingAssets/script/script_compressed_kor_1_1_u_p.bytes'
$index = Join-Path $game 'DNFM_Data/StreamingAssets/script/script_compressed_kor_sh.bytes'
$baseline = @(
    @{ Path = $assembly; Sha256 = 'FD9574E4F2A7FAFBDFCEF5E3B45AFEDB2AA59A7F70A1F154061A8AD91FA1D97C' }
    @{ Path = $metadata; Sha256 = 'E95A6D808A133593009628DA366C3F23C27ABF673F7793C65B5FC2C500A43877' }
    @{ Path = $group; Sha256 = 'D17DE83B0C9B2ACC00DAC7BECFE26487B9D65267FE72FF461731DA53245AC237' }
    @{ Path = $index; Sha256 = '905A3A3BC64CC5F3BCAF9AB175C788BD7E3135C14F4EE2323D4C3305374EE97F' }
)
foreach ($item in $baseline) {
    if ((Get-FileHash -LiteralPath $item.Path -Algorithm SHA256).Hash -ne $item.Sha256) {
        throw "Unsupported DNFM build. File fingerprint differs: $($item.Path)"
    }
}

$output = [IO.Path]::GetFullPath($OutputArchive, (Get-Location).ProviderPath)
$separator = [IO.Path]::DirectorySeparatorChar
$gamePrefix = $game.TrimEnd($separator) + $separator
if ($output.StartsWith($gamePrefix, [StringComparison]::OrdinalIgnoreCase) -or
    -not $output.EndsWith('.zip', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The output must be a ZIP file outside the game directory.'
}
if (Test-Path -LiteralPath $output) {
    throw "Output file already exists: $output"
}

$parent = Split-Path -Parent $output
$ancestor = $parent
while ($ancestor) {
    if (Test-Path -LiteralPath $ancestor) {
        $item = Get-Item -LiteralPath $ancestor -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Expected a regular output directory: $ancestor"
        }
    }
    $ancestor = Split-Path -Parent $ancestor
}

if (-not ('WindowsTextSample' -as [type])) {
    $source = @('ScriptBlockReader.cs', 'StrTable.cs', 'AndroidIndexAudit.cs', 'WindowsTextSample.cs')
    Add-Type -Path ($source | ForEach-Object { Join-Path $PSScriptRoot $_ })
}
$sample = [WindowsTextSample]::Build($group, $index, $metadata, $assembly, $CharacterSelect.IsPresent)

$entries = [ordered]@{
    'script_compressed_kor_1_1_u_p.bytes' = $sample.ScriptGroup
    'script_compressed_kor_sh.bytes' = $sample.ScriptIndex
}
$digests = [ordered]@{}
foreach ($entry in $entries.GetEnumerator()) {
    $digests[$entry.Key] = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entry.Value))
}
$manifest = [ordered]@{
    format = 'dnfm-windows-offline-text-sample-v1'
    logicalResource = 'script/string/string.kor.str'
    key = $sample.Key
    original = $sample.Before
    translation = $sample.After
    originalRecordBytes = $sample.OriginalRecordSize
    rebuiltRecordBytes = $sample.SampleRecordSize
    recordOffset = $sample.RecordOffset
    changedTextBytes = $sample.ChangedTextBytes
    unchangedGroupRecords = $sample.UnchangedGroupRecords
    shiftedIndexRecords = $sample.ShiftedIndexRecords
    launchTested = $false
    originalSha256 = [ordered]@{
        'script_compressed_kor_1_1_u_p.bytes' = $baseline[2].Sha256
        'script_compressed_kor_sh.bytes' = $baseline[3].Sha256
    }
    outputSha256 = $digests
}
$entries['sample.json'] = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 6))

[IO.Directory]::CreateDirectory($parent) | Out-Null
$temporary = Join-Path $parent ('.dnfm-offline-' + [guid]::NewGuid().ToString('N') + '.zip')
try {
    $file = [IO.File]::Open($temporary, 'CreateNew', 'Write', 'None')
    try {
        $zip = [IO.Compression.ZipArchive]::new($file, 'Create', $true)
        try {
            foreach ($item in $entries.GetEnumerator()) {
                $entry = $zip.CreateEntry($item.Key, 'Fastest')
                $stream = $entry.Open()
                try {
                    $stream.Write($item.Value, 0, $item.Value.Length)
                } finally {
                    $stream.Dispose()
                }
            }
        } finally {
            $zip.Dispose()
        }
    } finally {
        $file.Dispose()
    }

    $check = [IO.Compression.ZipFile]::OpenRead($temporary)
    try {
        foreach ($item in $digests.GetEnumerator()) {
            $stream = $check.GetEntry($item.Key).Open()
            try {
                if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $item.Value) {
                    throw "ZIP payload verification failed: $($item.Key)"
                }
            } finally {
                $stream.Dispose()
            }
        }
    } finally {
        $check.Dispose()
    }

    [IO.File]::Move($temporary, $output)
} finally {
    if (Test-Path -LiteralPath $temporary) {
        Remove-Item -LiteralPath $temporary -Force
    }
}

"Output: $output"
$manifest | ConvertTo-Json -Depth 6
