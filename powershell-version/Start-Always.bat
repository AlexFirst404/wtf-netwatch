@echo off
rem ASCII ONLY! See Install-Autostart.bat for why.
chcp 65001 >nul
cd /d "%~dp0"
title WTF NetWatch - keeper
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0WTF-Keeper.ps1" %*
echo.
echo Press any key to close...
pause >nul
