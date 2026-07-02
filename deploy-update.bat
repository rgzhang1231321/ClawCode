@echo off
REM ClawCode ????

setlocal enabledelayedexpansion

echo ======================================
echo ClawCode ????
echo ======================================
echo.

REM ??????????
if not exist "src\ClawCode.TUI\ClawCode.TUI.csproj" (
    echo [??] ?? ClawCode ??????????
    pause
    exit /b 1
)

REM ?? dotnet ?????
where dotnet >nul 2>nul
if errorlevel 1 (
    echo [??] ??? .NET SDK
    pause
    exit /b 1
)

echo [1/3] ??????...
cd /d "%~dp0"

set PUBLISH_DIR=%cd%\build\release
if exist "%PUBLISH_DIR%" (
    rmdir /s /q "%PUBLISH_DIR%"
)

dotnet publish src\ClawCode.TUI\ClawCode.TUI.csproj ^
    -c Release ^
    -o "%PUBLISH_DIR%" ^
    --self-contained ^
    -r win-x64 ^
    -p:PublishReadyToRun=true

if errorlevel 1 (
    echo [??] ????
    pause
    exit /b 1
)

echo [?] ????
echo.

set INSTALL_PATH=%LOCALAPPDATA%\ClawCode

echo [2/3] ???????...
taskkill /f /im clawcode.exe 2>nul
timeout /t 1 /nobreak >nul

echo [?] ?????
echo.

echo [3/3] ????...
xcopy /E /I /Y "%PUBLISH_DIR%\*" "%INSTALL_PATH%"
echo [?] ????
echo.

echo ======================================
echo ?????
echo ======================================
echo.
pause

