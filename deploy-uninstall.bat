@echo off
REM ClawCode ????

setlocal enabledelayedexpansion

echo ======================================
echo ClawCode ????
echo ======================================
echo.

set INSTALL_PATH=%LOCALAPPDATA%\ClawCode
set BIN_DIR=%LOCALAPPDATA%\ClawCode\bin

echo ???? ClawCode?
echo ????: %INSTALL_PATH%
echo.
set /p confirm="?? Y ???? (Y/N): "

if /i not "%confirm%"=="Y" (
    echo ?????
    pause
    exit /b 0
)

echo.
echo [1/3] ? PATH ???...

REM ? PATH ???
for /f "skip=2 tokens=3*" %%A in ('reg query HKCU\Environment /v PATH') do (
    set CURRENT_PATH=%%A %%B
)

if not "!CURRENT_PATH!"=="" (
    set CURRENT_PATH=!CURRENT_PATH:%BIN_DIR%;=!
    set CURRENT_PATH=!CURRENT_PATH:;%BIN_DIR%=!
    reg add HKCU\Environment /v PATH /t REG_EXPAND_SZ /d "!CURRENT_PATH!" /f >nul
)

echo [?] PATH ???
echo.

echo [2/3] ??????...
if exist "%INSTALL_PATH%" (
    rmdir /s /q "%INSTALL_PATH%"
)
echo [?] ?????
echo.

echo [3/3] ??????...
setx DUMMY "" >nul
echo [?] ???????
echo.

echo ======================================
echo ?????
echo ======================================
echo.
echo ??? CMD ? PowerShell ??
echo.
pause

