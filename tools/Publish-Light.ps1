#Requires -Version 7.2
# Build from a trusted full release. Neither the seed nor its PyInstaller worker is run.
param(
    [Parameter(Mandatory)] [string] $SeedExecutable,
    [string] $SeedSha256 = '8510A903D25252ABE29A268FA155734A8CC98C8DC21835AABEB3AF61D3E010E6',
    [string] $OutputDirectory = "$PSScriptRoot\..\output\release-light"
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$file = (Resolve-Path -LiteralPath $SeedExecutable).ProviderPath
if ((Get-FileHash -LiteralPath $file).Hash -ne $SeedSha256) { throw 'Full seed hash mismatch' }
$dest = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$workRoot = [IO.Directory]::CreateDirectory("$root\output").FullName
$w = Join-Path $workRoot ('light-' + [guid]::NewGuid().ToString('N'))

function Get-DesktopArchive([string] $Path) {
    # The uncompressed .NET bundle table stores offset, size, compressed size,
    # file type and length immediately before the main assembly name.
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        $reader.BaseStream.Position = $reader.BaseStream.Length - 65536
        $chunk = $reader.ReadBytes(65536)
        $i = [Text.Encoding]::Latin1.GetString($chunk).LastIndexOf('DnfmLocalization.dll', [StringComparison]::Ordinal)
        if ($i -lt 26 -or $chunk[$i-1] -ne 20 -or $chunk[$i-2] -ne 1 -or
            [BitConverter]::ToInt64($chunk, ($i-10)) -ne 0) { throw 'Unsupported .NET bundle' }
        $reader.BaseStream.Position = [BitConverter]::ToInt64($chunk, ($i-26))
        $length = [BitConverter]::ToInt64($chunk, ($i-18))
        [Reflection.Assembly]::Load($reader.ReadBytes([int]$length))
    } finally { $reader.Dispose() }
}

Push-Location $root
try {
    $seed = [IO.Directory]::CreateDirectory("$w\seed").FullName
    $data = [IO.Directory]::CreateDirectory("$w\data").FullName
    $a = Get-DesktopArchive $file
    foreach ($name in $a.GetManifestResourceNames()) {
        $out = switch ($name) {
            'BundledUiPack' { "$seed\ui.zip" }
            'BundledImageBuilder' { "$seed\DnfmImageBuilder.exe" }
            'ExpandedHudFont' { "$seed\font.ttf" }
            default {
                if ($name.StartsWith('Desktop.') -and $name -notmatch '\.onnx$|\.model\.bin$') {
                    Join-Path $data ($name.Substring(8) + '.br')
                }
            }
        }
        if (!$out) { continue }
        $s = $a.GetManifestResourceStream($name)
        $t = [IO.File]::Create($out)
        try { $s.CopyTo($t) } finally { $t.Dispose(); $s.Dispose() }
    }
    $s = [IO.Compression.BrotliStream]::new([IO.File]::OpenRead("$data\translation-memory.json.br"),
        [IO.Compression.CompressionMode]::Decompress)
    $t = [IO.File]::Create("$seed\memory.json")
    try { $s.CopyTo($t) } finally { $t.Dispose(); $s.Dispose() }
    uv run --no-project --python 3.12 python tools/Build-LightWorker.py $seed
    if ($LASTEXITCODE) { throw 'Worker packaging failed' }
    $publish = @(
        'publish', 'desktop', '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
        '-p:LightDesktop=true', '-p:PublishSingleFile=true', '-p:DebugType=None', '-p:DebugSymbols=false',
        '-p:NuGetAudit=false', '-p:EnableSingleFileAnalyzer=false', '-p:EnableRuntimePackDownload=false',
        '--artifacts-path', "$w\build", '-o', "$w\client", "-p:DesktopData=$data",
        "-p:TranslationMemoryFile=$seed\memory.json", "-p:ExpandedHudFontFile=$seed\font.ttf",
        "-p:UiPackFile=$seed\ui.zip", "-p:ImageBuilderFile=$seed\worker.zip"
    )
    # 8510A903 and this exact light recipe produced 1,601 identical patches for
    # 3,831 inputs. Any script, index, rule or component change disables the alias.
    if ($SeedSha256 -eq '8510A903D25252ABE29A268FA155734A8CC98C8DC21835AABEB3AF61D3E010E6' -and
        (Get-FileHash "$seed\worker.zip").Hash -eq 'B2BFFE9E7EC696BCE512E37D70F0D71E37A945164F9EEBD4B57E3EC4CDBE8DDE' -and
        (Get-FileHash 'tools/config/desktop-components.json').Hash -eq '3DE57F90E2FA5538C2B47426544D5AE2B197A1A14F7E8AD43E8900696A7E137D') {
        $aliases = @{
            EquivalentWorker = 'BundledImageBuilder'
            EquivalentModel = 'Desktop.model.bin'
            EquivalentDetector = 'Desktop.ch_PP-OCRv5_det_mobile.onnx'
            EquivalentReader = 'Desktop.korean_PP-OCRv5_rec_mobile.onnx'
        }
        foreach ($key in $aliases.Keys) {
            $inputStream = $a.GetManifestResourceStream($aliases[$key])
            try { $publish += "-p:$key=$((Get-FileHash -InputStream $inputStream).Hash)" }
            finally { $inputStream.Dispose() }
        }
    }
    dotnet @publish
    if ($LASTEXITCODE) { throw 'Client publish failed' }
    $client = "$w\client\DnfmLocalization.exe"
    (Get-FileHash $client).Hash | Set-Content "$w\client.sha256" -Encoding ascii
    $csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    $options = @(
        '/nologo', '/codepage:65001', '/target:winexe', '/platform:x64', '/optimize+',
        '/win32icon:desktop\DnfmLocalization.ico', '/reference:System.IO.Compression.dll',
        '/reference:System.IO.Compression.FileSystem.dll', "/resource:$client,client",
        "/resource:$w\client.sha256,digest", "/out:$w\DnfmLocalization.exe", 'tools\LightLauncher.cs'
    )
    & $csc @options
    if ($LASTEXITCODE) { throw 'Launcher build failed' }
    $final = Join-Path $dest 'DnfmLocalization.exe'
    if ($final -eq $file) { throw 'Output would replace the full seed' }
    & "$PSScriptRoot\Publish-BuildFile.ps1" -Source "$w\DnfmLocalization.exe" -Destination $final -Replace:(Test-Path -LiteralPath $final)
    Get-FileHash -LiteralPath $final
} finally {
    Pop-Location
    $dir = Get-Item -Force -LiteralPath $w -ErrorAction SilentlyContinue
    if ($dir -and $dir.FullName -eq $w -and $dir.Parent.FullName -eq $workRoot -and
        $dir.Name -match '^light-[0-9a-f]{32}$' -and !($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
