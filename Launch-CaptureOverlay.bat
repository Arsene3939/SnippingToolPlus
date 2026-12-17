@echo off
setlocal EnableExtensions
chcp 65001 >nul

set "EXE_DIR=%~dp0bin\Release\net8.0-windows10.0.22621.0"
set "EXE=%EXE_DIR%\SnippingToolPlus.exe"
set "INSTALL_BAT=%~dp0install.bat"

tasklist /FI "IMAGENAME eq SnippingToolPlus.exe" /FO CSV /NH 2>nul | find /I "SnippingToolPlus.exe" >nul
if not errorlevel 1 (
    echo 偵測到正在執行的 SnippingToolPlus，呼叫 install.bat 重新建置...
    call "%INSTALL_BAT%" -NoAutoStart -NoLaunch -NoPause
    if errorlevel 1 (
        pause
        exit /b 1
    )
)

if not exist "%EXE%" (
    echo SnippingToolPlus.exe not found. Please run install.bat or "dotnet build -c Release" first.
    pause
    exit /b 1
)

start "" /D "%EXE_DIR%" "%EXE%" --capture
endlocal
