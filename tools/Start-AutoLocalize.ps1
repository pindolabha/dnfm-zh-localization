param(
    [string] $GameRoot = 'D:\DNFM',
    [string] $PackPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'output\windows-localization-ui-labels.zip'),
    [string] $BackupRoot = '',
    [string] $LogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'output\auto-localize.log'),
    [int] $ArmedPollMilliseconds = 200,
    [int] $IdlePollMilliseconds = 1000,
    [int] $ApplyRetries = 4
)

$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class LocWatch {
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
}
'@

# One watcher at a time. A stale mutex left by a killed instance is reclaimed.
$instanceMutex = [Threading.Mutex]::new($false, 'Local\DNFM-AutoLocalize-Watcher')
$acquired = $false
try {
    $acquired = $instanceMutex.WaitOne(0)
} catch [Threading.AbandonedMutexException] {
    $acquired = $true
}
if (-not $acquired) {
    Write-Host 'The DNFM localization watcher is already running.'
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

# The patch script derives the same directory when -BackupRoot is omitted.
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

function Get-VisibleWindowsForPid([int] $ProcessId) {
    $result = [Collections.Generic.List[object]]::new()
    $cb = [LocWatch+EnumWindowsProc] {
        param([IntPtr] $hWnd, [IntPtr] $lParam)
        if (-not [LocWatch]::IsWindowVisible($hWnd)) { return $true }
        $owner = [uint32]0
        $null = [LocWatch]::GetWindowThreadProcessId($hWnd, [ref] $owner)
        if ([int]$owner -ne $ProcessId) { return $true }
        $text = [Text.StringBuilder]::new(512)
        $null = [LocWatch]::GetWindowTextW($hWnd, $text, $text.Capacity)
        $classBuffer = [Text.StringBuilder]::new(256)
        $null = [LocWatch]::GetClassNameW($hWnd, $classBuffer, $classBuffer.Capacity)
        $result.Add([pscustomobject]@{ Title = $text.ToString(); Class = $classBuffer.ToString() })
        return $true
    }
    $null = [LocWatch]::EnumWindows($cb, [IntPtr]::Zero)
    return $result.ToArray()
}

function Invoke-PackInstall([string] $Reason) {
    Write-Log "APPLY start ($Reason)"
    $started = Get-Date
    $lines = @()
    $code = -1
    try {
        # CreateNoWindow + redirected streams keep the helper fully invisible:
        # the patch must never flash a console while the game is starting.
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
    return [pscustomobject]@{ Ok = ($patched -eq $targets.Count); VersionMismatch = $versionMismatch; Patched = $patched }
}

function Invoke-TriggeredApply {
    $ok = $false
    for ($attempt = 1; $attempt -le $ApplyRetries -and -not $ok; $attempt++) {
        $result = Invoke-PackInstall ("window closed, attempt $attempt")
        $ok = $result.Ok
        if (-not $ok -and $result.VersionMismatch) {
            Write-Log 'ABORT pack does not match the installed game version; rebuild the pack first'
            return
        }
        if (-not $ok) { Start-Sleep -Milliseconds 300 }
    }
    if (-not $ok) {
        Write-Log 'WARN could not apply the pack; the game will start in Korean'
        return
    }
    # The updater should already be done, but check once more in case it
    # re-verified after our write.
    Start-Sleep -Milliseconds 1500
    $patched = Get-PatchedCount
    if ($patched -ne $targets.Count -and @(Get-Process -Name 'NGM64' -ErrorAction SilentlyContinue).Count -eq 0) {
        Write-Log ('RE-RESTORED patched={0}/{1}; applying once more' -f $patched, $targets.Count)
        $null = Invoke-PackInstall 're-apply after re-restore'
        $patched = Get-PatchedCount
    }
    Write-Log ('VERIFY patched={0}/{1}' -f $patched, $targets.Count)
}

$state = 'idle'
$patcherSeen = $false
$sessionId = 0
$gameSeen = $false

Write-Log '=== DNFM localization watcher started ==='
Write-Log ('GameRoot={0}' -f $GameRoot)
Write-Log ('Pack={0}' -f $PackPath)
Write-Log ('BackupRoot={0}' -f $effectiveBackupRoot)
Write-Log ('Current state: patched={0}/{1}' -f (Get-PatchedCount), $targets.Count)
if (@(Get-Process -Name 'DNFM' -ErrorAction SilentlyContinue).Count -gt 0) {
    Write-Log 'NOTE the game is already running; waiting for the next launch'
}

try {
    while ($true) {
        if ($state -eq 'idle') {
            # Cheap check once a second; nothing else runs while no game starts.
            $ngm = @([Diagnostics.Process]::GetProcessesByName('NGM64'))
            if ($ngm.Count -gt 0) {
                $sessionId++
                $patcherSeen = $false
                $state = 'armed'
                $ngmPid = 0
                try { $ngmPid = $ngm[0].Id } catch { }
                Write-Log ('SESSION {0} updater started pid={1}' -f $sessionId, $ngmPid)
                Start-Sleep -Milliseconds $ArmedPollMilliseconds
            } else {
                Start-Sleep -Milliseconds $IdlePollMilliseconds
            }
            continue
        }

        if ($state -eq 'armed') {
            $ngm = @([Diagnostics.Process]::GetProcessesByName('NGM64'))
            $ngmPid = 0
            if ($ngm.Count -gt 0) { try { $ngmPid = $ngm[0].Id } catch { $ngmPid = 0 } }
            if ($ngmPid -le 0) {
                Write-Log 'TRIGGER updater exited before its window was seen'
                Invoke-TriggeredApply
                $state = 'cooldown'
                continue
            }
            $windows = @(Get-VisibleWindowsForPid $ngmPid)
            $patcher = @($windows | Where-Object { $_.Title -eq 'Nexon Patcher' -or $_.Class -like 'ATL:*' })
            if ($patcher.Count -gt 0) {
                if (-not $patcherSeen) {
                    $patcherSeen = $true
                    Write-Log ('UPDATER-WINDOW-OPEN "{0}" [class={1}]' -f $patcher[0].Title, $patcher[0].Class)
                }
            } elseif ($patcherSeen) {
                Write-Log 'TRIGGER updater window closed'
                Invoke-TriggeredApply
                $state = 'cooldown'
                continue
            }
            Start-Sleep -Milliseconds $ArmedPollMilliseconds
            continue
        }

        if ($state -eq 'cooldown') {
            $ngm = @([Diagnostics.Process]::GetProcessesByName('NGM64'))
            $game = @([Diagnostics.Process]::GetProcessesByName('DNFM'))
            if ($game.Count -gt 0 -and -not $gameSeen) {
                $gameSeen = $true
                $gamePid = 0
                try { $gamePid = $game[0].Id } catch { }
                Write-Log ('GAME-PROCESS started pid={0}' -f $gamePid)
            }
            if ($ngm.Count -eq 0) {
                Write-Log 'SESSION finished; waiting for the next launch'
                $state = 'idle'
                $gameSeen = $false
            }
            Start-Sleep -Milliseconds 1000
        }
    }
} finally {
    Write-Log '=== watcher stopped ==='
    $writer.Dispose()
    try { $instanceMutex.ReleaseMutex() } catch { }
    $instanceMutex.Dispose()
}
