@echo off
rem ASCII ONLY! See Install-Autostart.bat for why.
chcp 65001 >nul
cd /d "%~dp0"
title WTF NetWatch - disable autostart
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0WTF-Autostart.ps1" -Remove
pause
