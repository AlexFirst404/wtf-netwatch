@echo off
rem ASCII ONLY: Cyrillic in a .bat together with chcp breaks cmd parsing.
chcp 65001 >nul
cd /d "%~dp0avalonia"
title WTF NetWatch - build
where dotnet >nul 2>&1
if errorlevel 1 (
  echo.
  echo   .NET SDK not found. Install .NET 9 SDK from https://dotnet.microsoft.com/download
  echo.
  if /i not "%~1"=="--no-pause" pause
  exit /b 1
)
where cargo >nul 2>&1
if errorlevel 1 (
  echo Rust MSVC toolchain not found. Install Rust and Visual Studio C++ Build Tools.
  if /i not "%~1"=="--no-pause" pause
  exit /b 1
)
echo.
echo   Building self-contained WTF-NetWatch.exe ...
echo   (first run downloads NuGet packages, may take a few minutes)
echo.
dotnet publish WtfNetWatch.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "%~dp0dist"
if errorlevel 1 (
  echo.
  echo   BUILD FAILED
  echo   If the error says the file is in use: close the running WTF-NetWatch.exe first.
  echo.
  if /i not "%~1"=="--no-pause" pause
  exit /b 1
)
echo.
echo   OK: dist\WTF-NetWatch.exe
echo.
if /i not "%~1"=="--no-pause" pause
