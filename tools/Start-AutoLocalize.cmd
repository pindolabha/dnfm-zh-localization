@echo off
setlocal
set "DNFM_PWSH=%ProgramFiles%\PowerShell\7\pwsh.exe"
if not exist "%DNFM_PWSH%" set "DNFM_PWSH=pwsh.exe"
start "" /min "%DNFM_PWSH%" -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "%~dp0Start-AutoLocalize.ps1"
echo.
echo   DNFM localization watcher started in the background.
echo   It waits for NGM64.exe, then applies the pack when the updater window closes.
echo   Nothing is installed for autostart: after a reboot, run this again.
echo.
echo   Stop it with Stop-AutoLocalize.cmd
echo   Log: output\auto-localize.log
echo.
ping -n 5 127.0.0.1 >nul
