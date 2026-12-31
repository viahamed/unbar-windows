@echo off
rem Standalone complete uninstaller for Unbar for Windows (all versions).
rem Double-click this file; it runs Unbar-Uninstaller.ps1 next to it.
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Unbar-Uninstaller.ps1" %*
echo.
pause
endlocal
