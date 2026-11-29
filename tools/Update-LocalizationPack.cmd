@echo off
setlocal
set "DNFM_PWSH=%ProgramFiles%\PowerShell\7\pwsh.exe"
if not exist "%DNFM_PWSH%" set "DNFM_PWSH=pwsh.exe"
"%DNFM_PWSH%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-LocalizationPack.ps1" %*
echo.
pause
