@echo off
REM ClawCode 
REM 

setlocal enabledelayedexpansion

echo ======================================
echo ClawCode ?
echo ======================================
echo.

REM 
if not exist "src\ClawCode.TUI\ClawCode.TUI.csproj" (
    echo  ClawCode 
    pause
    exit /b 1
)

REM ?? dotnet 
where dotnet >nul 2>nul
if errorlevel 1 (
    echo .NET SDK .NET 10.0 SDK
    echo ????: https://dotnet.microsoft.com/download
    pause
    exit /b 1
)

echo [1/4] 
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
    echo [??] 
    pause
    exit /b 1
)

echo [?] 
echo.

set INSTALL_PATH=%LOCALAPPDATA%\ClawCode

echo [2/4]  %INSTALL_PATH%
if not exist "%INSTALL_PATH%" mkdir "%INSTALL_PATH%"
echo [?] 
echo.

echo [3/4] 
xcopy /E /I /Y "%PUBLISH_DIR%\*" "%INSTALL_PATH%"
echo [?] ?????
echo.

echo [4/4] 
set BIN_DIR=%LOCALAPPDATA%\ClawCode\bin
if not exist "%BIN_DIR%" mkdir "%BIN_DIR%"

REM ??????
(
    echo @echo off
    echo REM ClawCode ????
    echo "%INSTALL_PATH%\clawcode.exe" %%*
) > "%BIN_DIR%\clawcode.bat"

REM ?? PATH (?????)
for /f "skip=2 tokens=3*" %%A in ('reg query HKCU\Environment /v PATH') do (
    set CURRENT_PATH=%%A %%B
)

if "!CURRENT_PATH!"=="" (
    reg add HKCU\Environment /v PATH /t REG_EXPAND_SZ /d "%BIN_DIR%"
) else (
    echo !CURRENT_PATH! | find /i "%BIN_DIR%" >nul
    if errorlevel 1 (
        reg add HKCU\Environment /v PATH /t REG_EXPAND_SZ /d "!CURRENT_PATH!;%BIN_DIR%"
    )
)

echo [?] ???????
echo.

echo ======================================
echo ?????
echo ======================================
echo.
echo ????: %INSTALL_PATH%
echo ????: %BIN_DIR%
echo.
echo ??:
echo   1. ?? CMD ? PowerShell
echo   2. ???????: clawcode
echo.
pause

