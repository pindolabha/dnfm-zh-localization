$targets = @(Get-CimInstance Win32_Process | Where-Object {
    $_.ProcessId -ne $PID -and
    $_.Name -like 'pwsh*' -and
    $_.CommandLine -match '-File\s+"?[^"]*Start-AutoLocalize\.ps1'
})
if ($targets.Count -eq 0) {
    Write-Host 'watcher is not running'
} else {
    foreach ($target in $targets) { Stop-Process -Id $target.ProcessId -Force -ErrorAction SilentlyContinue }
    Write-Host ('watcher stopped (pid ' + (($targets | ForEach-Object { $_.ProcessId }) -join ', ') + ')')
}
