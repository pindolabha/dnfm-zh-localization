#Requires -Version 7.0
param(
    [string] $GameRoot,
    [string] $PackPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'output/windows-localization-538BD216806B-BC623D3BB847.zip'),
    [ValidateRange(5,120)] [int] $Seconds = 90,
    [switch] $CheckOnly
)

$ErrorActionPreference = 'Stop'
$game = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$scriptRoot = Join-Path $game 'DNFM_Data/StreamingAssets/script'
$names = @('script_compressed_kor_1_1_u_p.bytes', 'script_compressed_kor_sh.bytes')
$shared = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
$share = if ($CheckOnly) { $shared } else { [IO.FileShare]::Read }

function Assert-LocalPath([string] $Path) {
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "不接受链接或重解析点：$Path"
    }
}

function Test-Running([string] $Name) {
    $processes = [Diagnostics.Process]::GetProcessesByName($Name)
    try { return ($processes.Length -gt 0) }
    finally { foreach ($process in $processes) { $process.Dispose() } }
}

function Assert-Idle {
    if ((Test-Running 'DNFM') -or (Test-Running 'NGM64')) {
        throw '请先退出游戏和更新器，再开启这次测试。'
    }
}

for ($dir = [IO.DirectoryInfo]::new($scriptRoot); $dir; $dir = $dir.Parent) { Assert-LocalPath $dir.FullName }
$zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackPath).Path)
try {
    $entry = $zip.GetEntry('localization.json')
    if (-not $entry -or $entry.Length -gt 1MB) { throw '请选择本项目生成的版本化纯文字包。' }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json -AsHashtable }
    finally { $reader.Dispose() }
    if ($manifest.format -ne 'dnfm-windows-text-localization-v1' -or $manifest.source -ne 'local translation memory') {
        throw '汉化包格式不匹配。'
    }
    foreach ($name in $names) {
        $expected = $manifest.outputSha256[$name]
        $payload = $zip.GetEntry($name)
        if ($expected -notmatch '^[0-9a-fA-F]{64}$' -or -not $payload -or $payload.Length -gt 64MB) { throw "汉化包清单无效：$name" }
        $stream = $payload.Open()
        try {
            if ((Get-FileHash -InputStream $stream).Hash -ne $expected) { throw "汉化包校验失败：$name" }
        } finally { $stream.Dispose() }
    }
} finally { $zip.Dispose() }

foreach ($target in @{ 'DNFM.exe' = $manifest.gameSha256; 'GameAssembly.dll' = $manifest.buildSha256 }.GetEnumerator()) {
    $path = Join-Path $game $target.Key
    Assert-LocalPath $path
    $stream = [IO.File]::Open($path, 'Open', 'Read', $shared)
    try { if ((Get-FileHash -InputStream $stream).Hash -ne $target.Value) { throw '游戏版本与纯文字包不匹配，不开启保护。' } }
    finally { $stream.Dispose() }
}

$handles = [Collections.Generic.List[IO.FileStream]]::new()
try {
    if (-not $CheckOnly) { Assert-Idle }
    foreach ($name in $names) {
        $path = Join-Path $scriptRoot $name
        Assert-LocalPath $path
        $handle = [IO.File]::Open($path, 'Open', 'Read', $share)
        $handles.Add($handle)
        if ((Get-FileHash -InputStream $handle).Hash -ne $manifest.outputSha256[$name]) {
            throw '当前游戏未安装匹配的纯文字包。请先退出其他汉化助手，恢复原版资源后再应用本项目的纯文字包。'
        }
    }
    if ($CheckOnly) { Write-Output 'CHECK OK'; return }
    Assert-Idle
    Write-Output 'READY: 临时保护已开启。只在不需要正式更新时正常启动游戏。按 Esc 可立即解除；启动报错请立即解除。'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt $Seconds) {
        if (-not [Console]::IsInputRedirected -and [Console]::KeyAvailable) {
            if ([Console]::ReadKey($true).Key -eq [ConsoleKey]::Escape) { break }
        }
        if ((Test-Running 'DNFM') -and -not (Test-Running 'NGM64')) {
            Write-Output '检测到游戏已启动、更新器已退出。请进游戏检查文字。'
            break
        }
        Start-Sleep -Milliseconds 200
    }
} finally {
    foreach ($handle in $handles) { $handle.Dispose() }
    if (-not $CheckOnly) { Write-Output 'RELEASED: 文件保护已解除。' }
}
