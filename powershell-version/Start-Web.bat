@echo off
rem ASCII ONLY! See Install-Autostart.bat for why.
chcp 65001 >nul
cd /d "%~dp0"
title WTF NetWatch - web
start "WTF NetWatch - collector" /min powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0WTF-NetWatch.ps1"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0WTF-Server.ps1" %*
echo.
echo Press any key to close...
pause >nul
