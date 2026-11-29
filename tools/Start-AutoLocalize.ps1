param(
    [string] $GameRoot = 'D:\DNFM',
    [string] $PackPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'output\windows-localization-ui-labels.zip'),
    [string] $BackupRoot = (Join-Path (Split-Path -Parent $PSScriptRoot) 'backups\equipment-test'),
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

$targets = @(
    @{ Name = 'script_compressed_kor_1_1_u_p.bytes'; Directory = 'DNFM_Data\StreamingAssets\script'; Original = 'D17DE83B0C9B2ACC00DAC7BECFE26487B9D65267FE72FF461731DA53245AC237'; Patched = 'C4415843662F9B42A461C1A2315AC45674B2507E92A562C3032EA70B9B8F4F5F' }
    @{ Name = 'script_compressed_kor_sh.bytes'; Directory = 'DNFM_Data\StreamingAssets\script'; Original = '905A3A3BC64CC5F3BCAF9AB175C788BD7E3135C14F4EE2323D4C3305374EE97F'; Patched = '6687CADFB14C3300DBC884549E1F93F38E1FFE2C38BB577566A0123F98779255' }
    @{ Name = 'resources.assets'; Directory = 'DNFM_Data'; Original = '624EB744BDBF603728FB80308D2DE1C232DB6E4E098464F48315FDF4A6972F5B'; Patched = 'F9FC111E4F01A265E89032CA160861196A04CEF86DA2BEA4977545FB70505C1D' }
    @{ Name = 'ui_scene_passmainwindow_uisublayer_passbody_aradpass.npk'; Directory = 'DNFM_Data\StreamingAssets\bundles'; Original = '3431882A7518908D348C25C50A9A817785E541E2E442BE86BAFE214892073ABD'; Patched = '79B765E25FAE47CFB5A2E1016A2CAD627EC95C05421ECFEDFCD4639C4CAA1516' }
    @{ Name = 'ui_scene_passmainwindow_uisublayer_passbody_avatarpass.npk'; Directory = 'DNFM_Data\StreamingAssets\bundles'; Original = '55F1FD4B4A80BD05DAA935D3665334BC7730F0DAF86DBD95DBE1C044DB037BC3'; Patched = '395CFC9B9EB4A3A1E33A8F718D9EC5549126A3A89637618182BE38296B80E7E1' }
    @{ Name = 'ui_scene_battlepassmainwindow_uisublayer.npk'; Directory = 'DNFM_Data\StreamingAssets\bundles'; Original = 'B91667CECF62770E4C59854EFE2A391A2B4FDC7E1EC61F4861F01444B475F4D7'; Patched = 'D8E14A82A4D4425D75D5AF77399DB564FE0C727D1DC27F05C18976DC833F6560' }
    @{ Name = 'ui_scene_avatarpassmainwindow_uisublayer.npk'; Directory = 'DNFM_Data\StreamingAssets\bundles'; Original = '5D44C7BBD67B4422E95DBA32D75942BFCE9BBC174D37FA678D0EC29A6ACEE026'; Patched = '5BCC5B49293443BB81B2BDD18E255F76C7BDC35D02C635B8D91F3B1C7F997568' }
    @{ Name = 'ui_scene_mixedboxitemlistpopupui.npk'; Directory = 'DNFM_Data\StreamingAssets\bundles'; Original = '15244BF6E1C349A58DF9832D7E0502C1DC37B82CA70CE31DDB7BAA3EF88441C8'; Patched = '32588ADE2C9D1F64AF382920E03008A3001953FD6CF74474A48F1457D3A41518' }
)
foreach ($target in $targets) { $target.Path = Join-Path (Join-Path $GameRoot $target.Directory) $target.Name }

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
    try {
        $lines = @(& $pwshPath -NoProfile -ExecutionPolicy Bypass -File $patchScript -GameRoot $GameRoot -ArchivePath $PackPath -BackupRoot $BackupRoot -Action Install 2>&1)
        $code = $LASTEXITCODE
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
