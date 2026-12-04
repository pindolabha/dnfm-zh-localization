param(
    [string] $GameRoot,
    [string] $LogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'output\launch-watch.log'),
    [int] $DurationSeconds = 900,
    [int] $IntervalMs = 100
)

$ErrorActionPreference = 'Stop'
$GameRoot = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class Win32Watch {
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
}
'@

$logDirectory = Split-Path -Parent $LogPath
if ($logDirectory -and -not (Test-Path -LiteralPath $logDirectory)) {
    $null = [IO.Directory]::CreateDirectory($logDirectory)
}
$writer = [IO.StreamWriter]::new($LogPath, $false, [Text.UTF8Encoding]::new($false))
$writer.AutoFlush = $true

function Write-Log([string] $Message) {
    $line = '{0}  {1}' -f (Get-Date).ToString('HH:mm:ss.fff'), $Message
    $writer.WriteLine($line)
    Write-Host $line
}

$scriptDirectory = $GameRoot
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

foreach ($target in $targets) {
    $target.Path = Join-Path (Join-Path $GameRoot $target.Directory) $target.Name
}

function Get-FileLabel([string] $Path, [string] $Original, [string] $Patched) {
    if (-not [IO.File]::Exists($Path)) { return 'Missing' }
    $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($hash -eq $Original) { return 'Original' }
    if ($hash -eq $Patched) { return 'Patched' }
    return 'Other:' + $hash.Substring(0, 12)
}

$fileState = @{}
foreach ($target in $targets) {
    $item = if ([IO.File]::Exists($target.Path)) { Get-Item -LiteralPath $target.Path } else { $null }
    $fileState[$target.Name] = [pscustomobject]@{
        Exists = $null -ne $item
        Length = if ($item) { $item.Length } else { -1 }
        Stamp  = if ($item) { $item.LastWriteTimeUtc.Ticks } else { 0 }
        Label  = Get-FileLabel $target.Path $target.Original $target.Patched
    }
}

$processPattern = 'DNFM|NGM|Nexon|BlackCipher|BlackXchg|UnityCrashHandler'
$knownProcesses = @{}
$knownWindows = @{}
$nextProcessPoll = [DateTime]::MinValue
$nextHeartbeat = (Get-Date).AddSeconds(15)

Write-Log '=== launch watch started ==='
Write-Log ('GameRoot: {0}   interval: {1} ms   duration: {2} s' -f $GameRoot, $IntervalMs, $DurationSeconds)
foreach ($target in $targets) {
    Write-Log ('FILE-INIT {0}  {1}  len={2}' -f $fileState[$target.Name].Label, $target.Name, $fileState[$target.Name].Length)
}
$interesting = @(Get-Process | Where-Object { $_.ProcessName -match $processPattern } | Sort-Object Id)
foreach ($process in $interesting) {
    $knownProcesses[$process.Id] = $process.ProcessName
    Write-Log ('PROC-INIT {0}.exe pid={1}' -f $process.ProcessName, $process.Id)
}

$deadline = (Get-Date).AddSeconds($DurationSeconds)
while ((Get-Date) -lt $deadline) {
    $now = Get-Date

    if ($now -ge $nextProcessPoll) {
        $nextProcessPoll = $now.AddMilliseconds(200)
        $current = @{}
        foreach ($process in @(Get-Process | Where-Object { $_.ProcessName -match $processPattern })) {
            $current[$process.Id] = $process.ProcessName
        }
        foreach ($id in $current.Keys) {
            if (-not $knownProcesses.ContainsKey($id)) {
                $name = $current[$id]
                $knownProcesses[$id] = $name
                $details = ''
                try {
                    $p = Get-CimInstance Win32_Process -Filter "ProcessId=$id" -ErrorAction Stop
                    if ($p.CommandLine) { $details = '  ' + $p.CommandLine }
                } catch { }
                Write-Log ('PROC+ {0}.exe pid={1}{2}' -f $name, $id, $details)
            }
        }
        foreach ($id in @($knownProcesses.Keys)) {
            if (-not $current.ContainsKey($id)) {
                Write-Log ('PROC- {0}.exe pid={1}' -f $knownProcesses[$id], $id)
                $knownProcesses.Remove($id)
            }
        }
    }

    $windows = @{}
    $callback = [Win32Watch+EnumWindowsProc] {
        param([IntPtr] $hWnd, [IntPtr] $lParam)
        if (-not [Win32Watch]::IsWindowVisible($hWnd)) { return $true }
        $text = [Text.StringBuilder]::new(512)
        $null = [Win32Watch]::GetWindowTextW($hWnd, $text, $text.Capacity)
        $title = $text.ToString()
        $classBuffer = [Text.StringBuilder]::new(256)
        $null = [Win32Watch]::GetClassNameW($hWnd, $classBuffer, $classBuffer.Capacity)
        $class = $classBuffer.ToString()
        if ([string]::IsNullOrWhiteSpace($title) -and $class -eq '') { return $true }
        $pidValue = [uint32]0
        $null = [Win32Watch]::GetWindowThreadProcessId($hWnd, [ref] $pidValue)
        $windows[$hWnd.ToInt64()] = [pscustomobject]@{
            Handle = $hWnd.ToInt64()
            Pid = [int]$pidValue
            Title = $title
            Class = $class
            Minimized = [Win32Watch]::IsIconic($hWnd)
        }
        return $true
    }
    $null = [Win32Watch]::EnumWindows($callback, [IntPtr]::Zero)

    foreach ($key in $windows.Keys) {
        $window = $windows[$key]
        $name = if ($knownProcesses.ContainsKey($window.Pid)) { $knownProcesses[$window.Pid] } else { '' }
        if (-not $name) {
            try {
                $p = Get-Process -Id $window.Pid -ErrorAction Stop
                $name = $p.ProcessName
                if ($name -match $processPattern) { $knownProcesses[$window.Pid] = $name }
            } catch { $name = '?' }
        }
        $descriptor = '"{0}" [class={1}] pid={2} ({3}) min={4}' -f $window.Title, $window.Class, $window.Pid, $name, $window.Minimized
        if (-not $knownWindows.ContainsKey($key)) {
            $knownWindows[$key] = $window
            Write-Log ('WIN+ ' + $descriptor)
        } elseif ($knownWindows[$key].Title -ne $window.Title -or $knownWindows[$key].Minimized -ne $window.Minimized) {
            Write-Log ('WIN~ ' + $descriptor)
            $knownWindows[$key] = $window
        }
    }
    foreach ($key in @($knownWindows.Keys)) {
        if (-not $windows.ContainsKey($key)) {
            $old = $knownWindows[$key]
            Write-Log ('WIN- "{0}" [class={1}] pid={2}' -f $old.Title, $old.Class, $old.Pid)
            $knownWindows.Remove($key)
        }
    }

    foreach ($target in $targets) {
        $item = if ([IO.File]::Exists($target.Path)) { Get-Item -LiteralPath $target.Path -ErrorAction SilentlyContinue } else { $null }
        if ($null -eq $item) {
            if ($fileState[$target.Name].Exists) {
                Write-Log ('FILE-MISSING {0}' -f $target.Name)
                $fileState[$target.Name] = [pscustomobject]@{ Exists = $false; Length = -1; Stamp = 0; Label = 'Missing' }
            }
            continue
        }
        $state = $fileState[$target.Name]
        if (-not $state.Exists -or $state.Length -ne $item.Length -or $state.Stamp -ne $item.LastWriteTimeUtc.Ticks) {
            $label = Get-FileLabel $target.Path $target.Original $target.Patched
            Write-Log ('FILE {0}->{1}  {2}  len={3}' -f $state.Label, $label, $target.Name, $item.Length)
            $fileState[$target.Name] = [pscustomobject]@{ Exists = $true; Length = $item.Length; Stamp = $item.LastWriteTimeUtc.Ticks; Label = $label }
        }
    }

    if ($now -ge $nextHeartbeat) {
        $nextHeartbeat = $now.AddSeconds(15)
        $visible = ($windows.Values | Where-Object { -not [string]::IsNullOrWhiteSpace($_.Title) }).Count
        Write-Log ('TICK processes={0} windows={1}' -f $knownProcesses.Count, $visible)
    }

    Start-Sleep -Milliseconds $IntervalMs
}

Write-Log '=== launch watch stopped (duration reached) ==='
$writer.Dispose()
