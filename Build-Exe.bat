@echo off
rem ASCII ONLY: Cyrillic in a .bat together with chcp breaks cmd parsing.
chcp 65001 >nul
cd /d "%~dp0"
title WTF NetWatch - build
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo.
  echo   C# compiler not found. Install .NET Framework 4.x.
  echo.
  pause
  exit /b 1
)
echo.
echo   Building WTF-NetWatch.exe ...
"%CSC%" /nologo /target:exe /platform:anycpu /optimize+ /out:"%~dp0WTF-NetWatch.exe" /reference:System.dll /reference:System.Core.dll "%~dp0src\*.cs"
if errorlevel 1 (
  echo.
  echo   BUILD FAILED
  echo   If the error says the file is in use: close the running WTF-NetWatch.exe first
  echo   ^(Ctrl+C in its window, or Task Manager^), then build again.
  echo.
  pause
  exit /b 1
)
echo.
echo   OK: WTF-NetWatch.exe
echo.
pause
