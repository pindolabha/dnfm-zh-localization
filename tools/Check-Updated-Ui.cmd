@echo off
setlocal
set "DNFM_BASELINE=%~dp0..\local\ui-resources-baseline.json"
if not exist "%DNFM_BASELINE%" set "DNFM_BASELINE=%~dp0..\docs\baselines\windows-ui-56.5.107.json"
node "%~dp0Inventory-UiResources.cjs" compare "D:\DNFM" "%DNFM_BASELINE%"
set "DNFM_RESULT=%ERRORLEVEL%"
pause
exit /b %DNFM_RESULT%
