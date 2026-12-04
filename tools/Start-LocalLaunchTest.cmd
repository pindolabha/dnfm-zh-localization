@echo off
setlocal
set "TEST_EXE=%~dp0..\output\local-launch-test\DnfmLocalization.LaunchTest.exe"
if not exist "%TEST_EXE%" (
    echo Local launch test is not built. See the Windows desktop section of README.md.
    if /i not "%~1"=="--check" pause
    exit /b 1
)
"%TEST_EXE%" %*
set "TEST_EXIT=%ERRORLEVEL%"
if /i not "%~1"=="--check" pause
exit /b %TEST_EXIT%
