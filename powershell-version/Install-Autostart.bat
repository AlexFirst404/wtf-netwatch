@echo off
rem ASCII ONLY! Cyrillic in a .bat together with chcp breaks cmd parsing.
rem All Russian text lives in WTF-Autostart.ps1 instead.
chcp 65001 >nul
cd /d "%~dp0"
title WTF NetWatch - enable autostart
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0WTF-Autostart.ps1"
pause
