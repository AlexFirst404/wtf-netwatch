@echo off
chcp 65001 >nul
title WTF NetWatch - network watchdog
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0WTF-NetWatch.ps1" %*
echo.
echo Press any key to close...
pause >nul
