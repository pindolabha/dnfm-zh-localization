param(
    [string] $GameRoot = 'D:\DNFM',
    [string] $PackPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'output\windows-localization-ui-labels.zip'),
    [string] $BackupRoot = '',
    [string] $LogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'output\auto-localize.log'),
    [int] $PollMilliseconds = 250,
    [int] $ApplyRetries = 20,
    [switch] $NoSessionProtection
)

$ErrorActionPreference = 'Stop'

# Single instance: two watchers would fight over the same resource files.
$instanceMutex = [Threading.Mutex]::new($false, 'Local\DNFM-AutoLocalize-Watcher')
$acquired = $false
try {
    $acquired = $instanceMutex.WaitOne(0)
} catch [Threading.AbandonedMutexException] {
    $acquired = $true
}
if (-not $acquired) {
    Write-Host 'Another DNFM auto-localize watcher is already running. Nothing to do.'
    exit 1
}

$logDirectory = Split-Path -Parent $LogPath
if ($logDirectory -and -not (Test-Path -LiteralPath $logDirectory)) { $null = [IO.Directory]::CreateDirectory($logDirectory) }
if ((Test-Path -LiteralPath $LogPath) -and (Get-Item -LiteralPath $LogPath).Length -gt 4194304) {
    Move-Item -LiteralPath $LogPath -Destination ($LogPath + '.1') -Force
}
$writer = [IO.StreamWriter]::new($LogPath, $true, [Text.UTF8Encoding]::new($false))
$writer.AutoFlush = $true

function Write-Log([string] $Message) {
    $line = '{0}  {1}' -f (Get-Date).ToString('HH:mm:ss.fff'), $Message
    $writer.WriteLine($line)
    Write-Host $line
}

$patchScript = Join-Path $PSScriptRoot 'Test-EquipmentPatch.ps1'
if (-not (Test-Path -LiteralPath $patchScript)) { throw "Missing patch script: $patchScript" }
if (-not (Test-Path -LiteralPath $PackPath)) { throw "Missing localization pack: $PackPath" }
$pwshPath = Join-Path $env:ProgramFiles 'PowerShell\7\pwsh.exe'
if (-not (Test-Path -LiteralPath $pwshPath)) { $pwshPath = 'pwsh.exe' }

$targets = @(Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'windows-localization-files.json') | ConvertFrom-Json -AsHashtable)
foreach ($target in $targets) { $target.Path = Join-Path (Join-Path $GameRoot $target.Directory) $target.Name }

$effectiveBackupRoot = $BackupRoot
if ([string]::IsNullOrWhiteSpace($effectiveBackupRoot)) {
    $groupFile = @($targets | Where-Object { $_.Name -eq 'script_compressed_kor_1_1_u_p.bytes' })
    $indexFile = @($targets | Where-Object { $_.Name -eq 'script_compressed_kor_sh.bytes' })
    if ($groupFile.Count -eq 1 -and $indexFile.Count -eq 1) {
        $effectiveBackupRoot = Join-Path (Split-Path -Parent $PSScriptRoot) ('backups\{0}-{1}' -f $indexFile[0].Original.Substring(0, 12), $groupFile[0].Original.Substring(0, 12))
    } else {
        $effectiveBackupRoot = '(auto)'
    }
}

$scriptTargets = @($targets | Where-Object { $_.Name -in @('script_compressed_kor_sh.bytes', 'script_compressed_kor_1_1_u_p.bytes') })
$gameExe = [IO.Path]::GetFullPath((Join-Path $GameRoot 'DNFM.exe'))

function Get-PatchedCount {
    $patched = 0
    foreach ($target in $targets) {
        if (-not [IO.File]::Exists($target.Path)) { continue }
        try {
            if ((Get-FileHash -LiteralPath $target.Path -Algorithm SHA256).Hash -eq $target.Patched) { $patched++ }
        } catch { }
    }
    return $patched
}

function Invoke-PackInstall([string] $Reason) {
    Write-Log "APPLY start ($Reason)"
    $started = Get-Date
    $lines = @()
    $code = -1
    try {
        $arguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}" -GameRoot "{1}" -ArchivePath "{2}" -Action Install' -f $patchScript, $GameRoot, $PackPath
        if (-not [string]::IsNullOrWhiteSpace($BackupRoot)) {
            $arguments += ' -BackupRoot "' + $BackupRoot + '"'
        }
        $startInfo = [Diagnostics.ProcessStartInfo]::new($pwshPath)
        $startInfo.Arguments = $arguments
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $startInfo.WorkingDirectory = $PSScriptRoot
        $process = [Diagnostics.Process]::Start($startInfo)
        $outTask = $process.StandardOutput.ReadToEndAsync()
        $errTask = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $code = $process.ExitCode
        $text = $outTask.GetAwaiter().GetResult() + "`n" + $errTask.GetAwaiter().GetResult()
        $lines = @($text -split "`r?`n" | Where-Object { $_ -ne '' })
        $process.Dispose()
    } catch {
        $lines = @($_.Exception.Message)
        $code = -1
    }
    $elapsed = ((Get-Date) - $started).TotalMilliseconds
    foreach ($line in $lines) { $text = [string]$line; if ($text.Trim()) { Write-Log ('  | ' + $text.Trim()) } }
    $patched = Get-PatchedCount
    Write-Log ('APPLY done exit={0} elapsed={1:N0} ms patched={2}/{3}' -f $code, $elapsed, $patched, $targets.Count)
    $versionMismatch = @($lines | Where-Object { [string]$_ -match 'does not match this (sample|localization pack)|unknown version' }).Count -gt 0
    return [pscustomobject]@{ Ok = ($code -eq 0 -and $patched -eq $targets.Count); VersionMismatch = $versionMismatch; Patched = $patched }
}

function Invoke-TriggeredApply {
    # The updater keeps the script files open; wait for it to exit before writing.
    $waited = 0
    while (@([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -gt 0 -and $waited -lt 180) {
        Start-Sleep -Seconds 1
        $waited++
    }
    if (@([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -gt 0) {
        Write-Log 'WARN updater is still running; leaving the resources available to the updater'
        return $false
    }
    $ok = $false
    for ($attempt = 1; $attempt -le $ApplyRetries -and -not $ok; $attempt++) {
        if (@([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -gt 0) {
            Write-Log 'WARN updater started again; deferring localization'
            return $false
        }
        $result = Invoke-PackInstall ("attempt $attempt")
        $ok = $result.Ok
        if (-not $ok -and $result.VersionMismatch) {
            Write-Log 'ABORT pack does not match the installed game version; rebuild the pack first'
            return $false
        }
        if (-not $ok) { Start-Sleep -Seconds 2 }
    }
    if (-not $ok) {
        Write-Log 'WARN could not apply the pack; the game will start in Korean'
        return $false
    }
    Start-Sleep -Milliseconds 1500
    $patched = Get-PatchedCount
    if ($patched -ne $targets.Count -and @([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -eq 0) {
        Write-Log ('RE-RESTORED patched={0}/{1}; applying once more' -f $patched, $targets.Count)
        $result = Invoke-PackInstall 're-apply after re-restore'
        $patched = $result.Patched
        $ok = $result.Ok
    }
    Write-Log ('VERIFY patched={0}/{1}' -f $patched, $targets.Count)
    return ($ok -and $patched -eq $targets.Count)
}

function Protect-SessionScripts {
    if ($scriptTargets.Count -ne 2) { return }
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    $game = $null
    while ($deadline.Elapsed.TotalSeconds -lt 15) {
        if (@([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -gt 0) { return }
        $game = Get-Process -Name DNFM -ErrorAction SilentlyContinue |
            Where-Object Path -eq $gameExe | Select-Object -First 1
        if ($game) { break }
        Start-Sleep -Milliseconds $PollMilliseconds
    }
    if (-not $game) { return }

    $streams = [Collections.Generic.List[IO.FileStream]]::new()
    $protected = $false
    try {
        foreach ($target in $scriptTargets) {
            if ($game.HasExited -or @([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -gt 0) { return }
            $resource = Get-Item -LiteralPath $target.Path -Force
            if ($resource.PSIsContainer -or ($resource.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Expected a regular script file: $($target.Name)"
            }
            # Verify through the same handle that keeps other writers out.
            $stream = [IO.File]::Open($target.Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            $streams.Add($stream)
            if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $target.Patched) {
                throw "Script changed before protection started: $($target.Name)"
            }
        }
        if ($game.HasExited -or @([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -gt 0) { return }
        $protected = $true
        Write-Log ('PROTECT enabled for {0} scripts (pid={1})' -f $streams.Count, $game.Id)
        while (-not $game.WaitForExit($PollMilliseconds)) {
            if (@([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -gt 0) { break }
        }
    } catch {
        Write-Log ('WARN session protection stopped: ' + $_.Exception.Message)
    } finally {
        foreach ($stream in $streams) { $stream.Dispose() }
        $game.Dispose()
        if ($protected) { Write-Log 'PROTECT released' }
    }
}

$state = 'idle'
$sessionId = 0
$lastStamp = $null
$stableCount = 0
$checkedStamp = $null

Write-Log '=== DNFM localization watcher started ==='
Write-Log ('GameRoot={0}' -f $GameRoot)
Write-Log ('Pack={0}' -f $PackPath)
Write-Log ('BackupRoot={0}' -f $effectiveBackupRoot)
Write-Log ('Current state: patched={0}/{1}' -f (Get-PatchedCount), $targets.Count)
if (@([Diagnostics.Process]::GetProcessesByName('DNFM')).Count -gt 0) {
    Write-Log 'NOTE the game is already running; waiting for the next launch'
}

try {
    while ($true) {
        try {
            if ($state -eq 'idle') {
                if (@([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -gt 0) {
                    $sessionId++
                    $state = 'armed'
                    $lastStamp = $null
                    $stableCount = 0
                    $checkedStamp = $null
                    Write-Log ('SESSION {0} updater started' -f $sessionId)
                    Start-Sleep -Milliseconds $PollMilliseconds
                } else {
                    Start-Sleep -Milliseconds 1000
                }
                continue
            }

            if ($state -eq 'armed') {
                $ngm = @([Diagnostics.Process]::GetProcessesByName('NGM64'))
                $game = @([Diagnostics.Process]::GetProcessesByName('DNFM'))
                $reason = $null
                if ($game.Count -gt 0) {
                    Write-Log ('GAME-PROCESS started pid={0}' -f $game[0].Id)
                    $reason = 'game started'
                } elseif ($ngm.Count -eq 0) {
                    $reason = 'updater exited'
                } else {
                    $stamp = (@($scriptTargets | ForEach-Object {
                        $item = [IO.FileInfo]::new($_.Path)
                        if ($item.Exists) { '{0}:{1}' -f $item.Length, $item.LastWriteTimeUtc.Ticks } else { 'missing' }
                    }) -join '|')
                    if ($stamp -ne $lastStamp) {
                        $lastStamp = $stamp
                        $stableCount = 0
                    } else {
                        $stableCount++
                    }
                    # The two script bundles are restored last; once they are
                    # stable and match the catalog, the updater has finished.
                    if ($stableCount -ge 4 -and $stamp -ne $checkedStamp) {
                        $checkedStamp = $stamp
                        $allOriginal = $true
                        foreach ($target in $scriptTargets) {
                            if ((Get-FileHash -LiteralPath $target.Path -Algorithm SHA256).Hash -ne $target.Original) {
                                $allOriginal = $false
                                break
                            }
                        }
                        if ($allOriginal) { $reason = 'scripts restored' }
                    }
                    if (-not $reason) {
                        Start-Sleep -Milliseconds $PollMilliseconds
                        continue
                    }
                }
                Write-Log ('TRIGGER {0}' -f $reason)
                $applied = Invoke-TriggeredApply
                if ($applied -and -not $NoSessionProtection) {
                    Protect-SessionScripts
                    $state = 'idle'
                } else {
                    $state = 'cooldown'
                }
                continue
            }

            if ($state -eq 'cooldown') {
                if (@([Diagnostics.Process]::GetProcessesByName('NGM64')).Count -eq 0) {
                    Write-Log 'SESSION finished; waiting for the next launch'
                    $state = 'idle'
                }
                Start-Sleep -Milliseconds 1000
            }
        } catch {
            Write-Log ('ERROR ' + $_.Exception.Message)
            Start-Sleep -Milliseconds 1000
        }
    }
} finally {
    Write-Log '=== watcher stopped ==='
    $writer.Dispose()
    try { $instanceMutex.ReleaseMutex() } catch { }
    $instanceMutex.Dispose()
}



