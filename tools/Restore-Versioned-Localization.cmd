@echo off
setlocal
if "%~1"=="" (
    echo Drag the versioned localization ZIP onto this file.
    pause
    exit /b 2
)
set "DNFM_PWSH=%ProgramFiles%\PowerShell\7\pwsh.exe"
if not exist "%DNFM_PWSH%" set "DNFM_PWSH=pwsh.exe"
"%DNFM_PWSH%" -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Test-EquipmentPatch.ps1" -VersionedPack -ArchivePath "%~1" -Action Restore
exit /b %ERRORLEVEL%
