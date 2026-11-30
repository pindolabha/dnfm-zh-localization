#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Rebuild')]
param(
    [string] $GameRoot = 'D:\DNFM',
    [Parameter(Mandatory, ParameterSetName = 'Import')] [string] $ArchivePath,
    [Parameter(ParameterSetName = 'Rebuild')]
    [string] $TranslationMemory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'local\translation-memory.json'),
    [Parameter(ParameterSetName = 'Import')] [switch] $SaveTranslationMemory,
    [string] $HudOriginalTextPath = (Join-Path $PSScriptRoot 'town-hud-original-text.json'),
    [string] $OriginalScriptRoot,
    [string] $OutputArchive
)

$ErrorActionPreference = 'Stop'
$game = (Resolve-Path -LiteralPath $GameRoot).Path
$fromShifeng = $PSCmdlet.ParameterSetName -eq 'Import'
$archive = if ($fromShifeng) { (Resolve-Path -LiteralPath $ArchivePath).Path } else { '' }
$memory = if ($fromShifeng) { '' } else { (Resolve-Path -LiteralPath $TranslationMemory).Path }
$project = Split-Path -Parent $PSScriptRoot
$memoryOutput = Join-Path $project 'local\translation-memory.json'
if ($SaveTranslationMemory -and (Test-Path -LiteralPath $memoryOutput)) {
    throw "Translation memory already exists: $memoryOutput"
}
if (-not $OriginalScriptRoot) {
    $OriginalScriptRoot = Join-Path $game 'DNFM_Data\StreamingAssets\script'
}
$original = (Resolve-Path -LiteralPath $OriginalScriptRoot).Path
$group = 'script_compressed_kor_1_1_u_p.bytes'
$index = 'script_compressed_kor_sh.bytes'
$originalHashes = [ordered]@{}
foreach ($name in $group, $index) {
    $originalHashes[$name] = (Get-FileHash -LiteralPath (Join-Path $original $name) -Algorithm SHA256).Hash
}
$knownPatchedGroups = @(
    '7227BD9F5B7D1950265BABC14DC0E70796F05DF19C27EE1CAA5203C009352F35',
    'FB8F69B186F24238EAD2F0E6615D608DBD6E48EBA1D39C28302876AEDA84BEDE',
    'C4415843662F9B42A461C1A2315AC45674B2507E92A562C3032EA70B9B8F4F5F', '719E015ED401A6F0D952AAC108CC7461B1C648E0777A26EAB4E00BF790654872',
    '39ACC459D9BE971C47AAF02E4630C4E107EDE768759172C6E4DE413405F95E25'
)
$knownPatchedIndexes = @(
    'AB33620CE6BDAB709B93C82FC8DE80F315D25E91D18DB6B4B9DFB7B44EC1E768',
    '6687CADFB14C3300DBC884549E1F93F38E1FFE2C38BB577566A0123F98779255', '40B536965AC5BB83B2FA43E674B69F46C6DC0F299F924BAC701E3DBF0EECE2B2',
    '1427372F5F76ABBB5EA7A65B6FF397FA964E5F28F2E4D785CCC4FE67DF0416AC'
)
if ($originalHashes[$group] -in $knownPatchedGroups -or $originalHashes[$index] -in $knownPatchedIndexes) {
    throw 'Build from unmodified game files or specify a verified original backup with -OriginalScriptRoot.'
}
$buildFingerprint = (Get-FileHash -LiteralPath (Join-Path $game 'GameAssembly.dll') -Algorithm SHA256).Hash
$exeHash = (Get-FileHash -LiteralPath (Join-Path $game 'DNFM.exe') -Algorithm SHA256).Hash
if ($fromShifeng) {
    $verifiedInputs = @{
        $archive = 'E4075A606AF5299CBD18F80A12685327CFAB67B4EA8210AE0825F7A6CE39B289'
        (Join-Path $game 'GameAssembly.dll') = 'FD9574E4F2A7FAFBDFCEF5E3B45AFEDB2AA59A7F70A1F154061A8AD91FA1D97C'
        (Join-Path $game 'DNFM_Data\il2cpp_data\Metadata\global-metadata.dat') = 'E95A6D808A133593009628DA366C3F23C27ABF673F7793C65B5FC2C500A43877'
        (Join-Path $original $group) = 'D17DE83B0C9B2ACC00DAC7BECFE26487B9D65267FE72FF461731DA53245AC237'
        (Join-Path $original $index) = '905A3A3BC64CC5F3BCAF9AB175C788BD7E3135C14F4EE2323D4C3305374EE97F'
    }
    foreach ($entry in $verifiedInputs.GetEnumerator()) {
        if ((Get-FileHash -LiteralPath $entry.Key -Algorithm SHA256).Hash -ne $entry.Value) {
            throw "Build or archive does not match the pinned inputs: $($entry.Key)"
        }
    }
}
if (-not $OutputArchive) {
    $version = $originalHashes[$index].Substring(0, 12) + "-" + $originalHashes[$group].Substring(0, 12)
    $OutputArchive = Join-Path $project "output\windows-localization-$version.zip"
}

$output = [IO.Path]::GetFullPath($OutputArchive, (Get-Location).ProviderPath)
$gamePrefix = $game.TrimEnd('\') + '\'
if (-not $output.EndsWith('.zip', [StringComparison]::OrdinalIgnoreCase) -or
    $output.StartsWith($gamePrefix, [StringComparison]::OrdinalIgnoreCase) -or
    (Test-Path -LiteralPath $output)) {
    throw 'Choose a new ZIP file outside the game directory.'
}
$parent = Split-Path -Parent $output
for ($directory = $parent; $directory; $directory = Split-Path -Parent $directory) {
    if (Test-Path -LiteralPath $directory) {
        $item = Get-Item -LiteralPath $directory -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Expected a regular output directory: $directory"
        }
    }
}

if (-not ('WindowsLocalizationPack' -as [type])) {
    Add-Type -Path (@('ScriptBlockReader.cs','StrTable.cs','WindowsLocalizationPack.cs') |
        ForEach-Object { Join-Path $PSScriptRoot $_ })
}
$pack = [WindowsLocalizationPack]::Build($archive, $game, $original, $memory, (Resolve-Path -LiteralPath $HudOriginalTextPath).Path)
$entries = [ordered]@{ $group = $pack.Group; $index = $pack.Index }
$hashes = [ordered]@{}
foreach ($entry in $entries.GetEnumerator()) {
    $hashes[$entry.Key] = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entry.Value))
}
$manifest = [ordered]@{
    format = 'dnfm-windows-text-localization-v1'
    source = $(if ($fromShifeng) { 'Shifeng 2227' } else { 'local translation memory' })
    gameSha256 = $exeHash
    buildSha256 = $buildFingerprint
    unmatchedRows = $pack.UnmatchedRows
    changedSourceRows = $pack.ChangedSourceRows
    fallbackRows = $pack.FallbackRows
    changedTables = $pack.ChangedTables
    changedRows = $pack.ChangedRows
    preservedRows = $pack.PreservedRows
    skippedTables = @($pack.SkippedTables)
    tables = @($pack.Tables)
    originalSha256 = $originalHashes
    outputSha256 = $hashes
}
$entries['localization.json'] = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 5))
if (-not $fromShifeng) {
    $jsonOptions = [System.Text.Json.JsonSerializerOptions]::new()
    $jsonOptions.PropertyNamingPolicy = [System.Text.Json.JsonNamingPolicy]::CamelCase
    $jsonOptions.DefaultIgnoreCondition = [System.Text.Json.Serialization.JsonIgnoreCondition]::WhenWritingNull
    $jsonOptions.Encoder = [System.Text.Encodings.Web.JavaScriptEncoder]::Create([System.Text.Unicode.UnicodeRanges]::All)
    $jsonOptions.WriteIndented = $true
    $entries['pending-translations.json'] = [System.Text.Json.JsonSerializer]::SerializeToUtf8Bytes(
        $pack.PendingTranslations, $pack.PendingTranslations.GetType(), $jsonOptions)
}
$null = [IO.Directory]::CreateDirectory($parent)
$temporary = Join-Path $parent ('.dnfm-localization-' + [guid]::NewGuid().ToString('N') + '.zip')
try {
    $file = [IO.File]::Open($temporary, 'CreateNew', 'Write', 'None')
    try {
        $zip = [IO.Compression.ZipArchive]::new($file, 'Create', $true)
        try {
            foreach ($entry in $entries.GetEnumerator()) {
                $stream = $zip.CreateEntry($entry.Key, 'Fastest').Open()
                try { $stream.Write($entry.Value, 0, $entry.Value.Length) } finally { $stream.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $file.Dispose() }
    $check = [IO.Compression.ZipFile]::OpenRead($temporary)
    try {
        foreach ($name in $hashes.Keys) {
            $stream = $check.GetEntry($name).Open()
            try {
                if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $hashes[$name]) {
                    throw "ZIP payload verification failed: $name"
                }
            } finally { $stream.Dispose() }
        }
    } finally { $check.Dispose() }
    [IO.File]::Move($temporary, $output)
} finally {
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
}
if ($SaveTranslationMemory) {
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $memoryOutput))
    $stream = [IO.File]::Open($memoryOutput, 'CreateNew', 'Write', 'None')
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes([System.Text.Json.JsonSerializer]::Serialize($pack.TranslationMemory, $pack.TranslationMemory.GetType()))
        $stream.Write($bytes, 0, $bytes.Length)
    } finally { $stream.Dispose() }
    Write-Host "Translation memory: $memoryOutput"
}
Write-Host "Output: $output"
[pscustomobject]$manifest | Select-Object -Property changedTables, changedRows, preservedRows, unmatchedRows, changedSourceRows, fallbackRows, skippedTables, outputSha256 | ConvertTo-Json -Depth 5
