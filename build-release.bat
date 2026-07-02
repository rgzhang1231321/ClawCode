@echo off
REM ClawCode Release Build Script (ANSI Encoded)
REM Compiles the project and prepares for Inno Setup packaging

setlocal enabledelayedexpansion

cd /d "%~dp0"

echo ======================================
echo ClawCode Release Build
echo ======================================
echo.

REM Check if .NET SDK is installed
where dotnet >nul 2>nul
if errorlevel 1 (
    echo [Error] .NET SDK not found
    echo Please install .NET 10.0 SDK from:
    echo https://dotnet.microsoft.com/download
    pause
    exit /b 1
)

REM Display .NET version
echo [Check] .NET SDK Version:
dotnet --version
echo.

REM Check project file
if not exist "src\ClawCode.TUI\ClawCode.TUI.csproj" (
    echo [Error] Project file not found
    echo Please run this script from the project root directory
    pause
    exit /b 1
)

REM Clean old build
set BUILD_DIR=%cd%\build\release
if exist "%BUILD_DIR%" (
    echo [Clean] Removing old build...
    rmdir /s /q "%BUILD_DIR%"
)

REM Create build directory
if not exist "%BUILD_DIR%" mkdir "%BUILD_DIR%"

REM Build Release version
echo [Build] Publishing Release version...
echo.

dotnet publish src\ClawCode.TUI\ClawCode.TUI.csproj ^
    -c Release ^
    -o "%BUILD_DIR%" ^
    --self-contained ^
    -r win-x64 ^
    -p:PublishReadyToRun=true ^
    -p:PublishTrimmed=false

if errorlevel 1 (
    echo [Error] Build failed
    pause
    exit /b 1
)

echo.
echo ======================================
echo Build Complete!
echo ======================================
echo.

REM Verify output
if exist "%BUILD_DIR%\clawcode.exe" (
    echo [Success] Executable created:
    echo   Location: %BUILD_DIR%\clawcode.exe
    echo.

    REM Count DLL files
    setlocal enabledelayedexpansion
    set COUNT=0
    for /r "%BUILD_DIR%" %%f in (*.dll) do (
        set /a COUNT+=1
    )

    echo   Dependencies: !COUNT! DLL files
    echo.
    echo Next Steps:
    echo   1. Download Inno Setup from:
    echo      https://jrsoftware.org/isdl.php
    echo   2. Open: installer\ClawCode.iss
    echo   3. Click Compile to generate Setup EXE
    echo.
) else (
    echo [Error] Executable not found
    pause
    exit /b 1
)

pause
