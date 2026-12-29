@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-MediaServer.ps1" -ExportJellyfin
set "EXPORT_EXIT=%ERRORLEVEL%"
pause
exit /b %EXPORT_EXIT%
