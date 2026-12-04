param([int] $Seconds = 240, [string] $GameRoot)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$game = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$catalog = @(Get-Content -Raw (Join-Path $project 'tools\config\windows-localization-files.json') | ConvertFrom-Json)
$log = Join-Path $project 'output\launch-trace.log'
$null = [IO.Directory]::CreateDirectory((Split-Path -Parent $log))
if (Test-Path $log) { Remove-Item $log -Force }
function Write-Trace([string] $text) {
    $line = '{0:HH:mm:ss.fff} {1}' -f (Get-Date), $text
    Add-Content -LiteralPath $log -Value $line -Encoding UTF8
}
$files = @{}
foreach ($entry in $catalog) {
    $path = Join-Path $game $entry.Directory
    $path = Join-Path $path $entry.Name
    if (Test-Path $path) {
        $item = Get-Item $path
        $files[$entry.Name] = [pscustomobject]@{ Path = $path; Hash = (Get-FileHash $path -Algorithm SHA256).Hash; Time = $item.LastWriteTimeUtc }
    }
}
Write-Trace ("START tracked={0} patchedExpected={1}" -f $files.Count, ($catalog | Where-Object { $_.Name -eq 'resources.assets' }).Patched)
$end = (Get-Date).AddSeconds($Seconds)
$lastNgm = $false; $lastGame = $false
while ((Get-Date) -lt $end) {
    $ngm = @([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -gt 0
    $gameProc = @([Diagnostics.Process]::GetProcessesByName('DNFM')).Count -gt 0
    if ($ngm -ne $lastNgm) { Write-Trace ("NGM64 " + $(if ($ngm) {'started'} else {'exited'})); $lastNgm = $ngm }
    if ($gameProc -ne $lastGame) { Write-Trace ("DNFM " + $(if ($gameProc) {'started'} else {'exited'})); $lastGame = $gameProc }
    foreach ($name in $files.Keys) {
        $item = Get-Item $files[$name].Path -ErrorAction SilentlyContinue
        if (-not $item) { continue }
        if ($item.LastWriteTimeUtc -ne $files[$name].Time) {
            $newHash = (Get-FileHash $files[$name].Path -Algorithm SHA256).Hash
            $kind = if ($newHash -eq $files[$name].Hash) { 'same-hash' } else { 'changed' }
            Write-Trace ("FILE {0} {1} {2} -> {3}" -f $name, $kind, $files[$name].Time.ToString('HH:mm:ss.fff'), $item.LastWriteTimeUtc.ToString('HH:mm:ss.fff'))
            $files[$name].Hash = $newHash
            $files[$name].Time = $item.LastWriteTimeUtc
        }
    }
    Start-Sleep -Milliseconds 500
}
Write-Trace 'END'
