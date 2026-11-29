@echo off
setlocal
set "DNFM_PWSH=%ProgramFiles%\PowerShell\7\pwsh.exe"
if not exist "%DNFM_PWSH%" set "DNFM_PWSH=pwsh.exe"
"%DNFM_PWSH%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Stop-AutoLocalize.ps1"
echo.
ping -n 3 127.0.0.1 >nul
