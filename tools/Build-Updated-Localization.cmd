@echo off
setlocal
set "DNFM_PWSH=%ProgramFiles%\PowerShell\7\pwsh.exe"
if not exist "%DNFM_PWSH%" set "DNFM_PWSH=pwsh.exe"
"%DNFM_PWSH%" -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Build-WindowsLocalization.ps1"
set "DNFM_RESULT=%ERRORLEVEL%"
pause
exit /b %DNFM_RESULT%
