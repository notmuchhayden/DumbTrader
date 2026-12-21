@echo off
setlocal
cd /d "%~dp0"

set "VERSION=%~1"
if "%VERSION%"=="" set "VERSION=1.0.10"

echo Building DumbTrader installer (Version: %VERSION%)...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0installer\publish-win-x86.ps1" -Version "%VERSION%"
if errorlevel 1 (
    echo.
    echo [ERROR] Installer build failed.
    pause
    exit /b 1
)

echo.
echo [DONE] Installer build completed: artifacts\installer\DumbTraderSetup-%VERSION%-win-x86.exe
pause
