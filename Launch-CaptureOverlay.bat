@echo off
set "EXE=%~dp0bin\Release\net8.0-windows10.0.22621.0\SnippingToolPlus.exe"
if not exist "%EXE%" (
    echo SnippingToolPlus.exe not found. Please run install.bat or "dotnet build -c Release" first.
    pause
    exit /b 1
)
start "" "%EXE%" --capture
