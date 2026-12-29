@echo off
setlocal
if /I "%~1"=="-Unattended" goto unattended
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-MediaServer.ps1"
set "START_EXIT=%ERRORLEVEL%"
pause
exit /b %START_EXIT%

:unattended
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0Start-MediaServer.ps1" -Unattended
exit /b %ERRORLEVEL%
