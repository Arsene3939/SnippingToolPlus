@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul

set "PROJ_DIR=%~dp0"
set "CSPROJ=%PROJ_DIR%SnippingToolPlus.csproj"
set "NO_AUTOSTART=0"
set "NO_LAUNCH=0"
set "NO_PAUSE=0"

:parse_args
if "%~1"=="" goto :args_done
if /i "%~1"=="-NoAutoStart" (
    set "NO_AUTOSTART=1"
    shift
    goto :parse_args
)
if /i "%~1"=="--no-autostart" (
    set "NO_AUTOSTART=1"
    shift
    goto :parse_args
)
if /i "%~1"=="/NoAutoStart" (
    set "NO_AUTOSTART=1"
    shift
    goto :parse_args
)
if /i "%~1"=="-NoLaunch" (
    set "NO_LAUNCH=1"
    shift
    goto :parse_args
)
if /i "%~1"=="--no-launch" (
    set "NO_LAUNCH=1"
    shift
    goto :parse_args
)
if /i "%~1"=="/NoLaunch" (
    set "NO_LAUNCH=1"
    shift
    goto :parse_args
)
if /i "%~1"=="-NoPause" (
    set "NO_PAUSE=1"
    shift
    goto :parse_args
)
if /i "%~1"=="--no-pause" (
    set "NO_PAUSE=1"
    shift
    goto :parse_args
)
if /i "%~1"=="/NoPause" (
    set "NO_PAUSE=1"
    shift
    goto :parse_args
)
if /i "%~1"=="-h" goto :usage
if /i "%~1"=="--help" goto :usage
if /i "%~1"=="-Help" goto :usage
if "%~1"=="/?" goto :usage

echo [錯誤] 未知的參數：%~1
echo.
goto :usage_error

:args_done
echo === 剪取工具 Plus (SnippingToolPlus) 安裝腳本 ===

rem 1. Check .NET 8 SDK
where dotnet >nul 2>&1
if errorlevel 1 (
    echo [錯誤] 找不到 dotnet CLI。請先執行：winget install Microsoft.DotNet.SDK.8
    goto :fail
)
dotnet --list-sdks 2>nul | findstr /r "^8\." >nul 2>&1
if errorlevel 1 (
    echo [警告] 未偵測到 .NET 8 SDK，建議執行：winget install Microsoft.DotNet.SDK.8
)

rem 2. Check FFmpeg / FFprobe
set "HAS_FFMPEG=1"
where ffmpeg >nul 2>&1
if errorlevel 1 set "HAS_FFMPEG=0"
where ffprobe >nul 2>&1
if errorlevel 1 set "HAS_FFMPEG=0"
if "%HAS_FFMPEG%"=="0" (
    echo [警告] 系統 PATH 中找不到 ffmpeg / ffprobe！錄影與剪輯功能需要 FFmpeg。
    echo 請先執行：winget install Gyan.FFmpeg  （安裝後請重開終端機再執行本腳本）
)

rem 2.5. Stop any running SnippingToolPlus instance before building (avoid locked exe)
tasklist /FI "IMAGENAME eq SnippingToolPlus.exe" /FO CSV /NH 2>nul | find /I "SnippingToolPlus.exe" >nul
if errorlevel 1 goto :after_stop_instance

echo 偵測到正在執行的 SnippingToolPlus，正在結束舊程序...
taskkill /F /T /IM SnippingToolPlus.exe >nul 2>&1
set "WAIT_COUNT=0"
:wait_kill_loop
tasklist /FI "IMAGENAME eq SnippingToolPlus.exe" /FO CSV /NH 2>nul | find /I "SnippingToolPlus.exe" >nul
if errorlevel 1 (
    echo 已結束舊版 SnippingToolPlus 程序。
    goto :after_stop_instance
)
set /a WAIT_COUNT+=1
if %WAIT_COUNT% geq 10 (
    echo [錯誤] 無法結束正在執行的 SnippingToolPlus.exe，請手動關閉後重試。
    goto :fail
)
ping -n 2 127.0.0.1 >nul
goto :wait_kill_loop

:after_stop_instance

rem 3. Build Release
echo 正在編譯 Release 版本...
dotnet build "%CSPROJ%" -c Release --nologo
if errorlevel 1 (
    echo [錯誤] 編譯失敗，請檢查上方錯誤訊息。
    goto :fail
)

set "EXE_DIR=%PROJ_DIR%bin\Release\net8.0-windows10.0.22621.0"
set "EXE=%EXE_DIR%\SnippingToolPlus.exe"
if not exist "%EXE%" (
    echo [錯誤] 找不到編譯輸出檔：%EXE%
    goto :fail
)

rem 4. Create Start Menu Shortcut
set "LNK_NAME=剪取工具 Plus.lnk"
set "LNK_TARGET=%EXE%"
set "LNK_WORKDIR=%EXE_DIR%"
set "LNK_DESC=剪取工具 Plus — 60fps 螢幕錄影、逐幀剪輯與快速標記截圖 (Alt+Shift+S)"
set "START_MENU_LNK="
set "TMP_LNK_OUT=%TEMP%\stp_lnk_%RANDOM%%RANDOM%.txt"

powershell -NoProfile -ExecutionPolicy Bypass -Command "$p = Join-Path ([Environment]::GetFolderPath('Programs')) $env:LNK_NAME; $ws = New-Object -ComObject WScript.Shell; $sc = $ws.CreateShortcut($p); $sc.TargetPath = $env:LNK_TARGET; $sc.WorkingDirectory = $env:LNK_WORKDIR; $sc.Description = $env:LNK_DESC; $sc.Save(); [IO.File]::WriteAllText($env:TMP_LNK_OUT, $p, (New-Object System.Text.UTF8Encoding($false)))"
if errorlevel 1 (
    if exist "%TMP_LNK_OUT%" del /q "%TMP_LNK_OUT%" >nul 2>&1
    echo [錯誤] 建立開始功能表捷徑失敗。
    goto :fail
)
if exist "%TMP_LNK_OUT%" (
    set /p START_MENU_LNK=<"%TMP_LNK_OUT%"
    del /q "%TMP_LNK_OUT%" >nul 2>&1
)
echo 已建立開始功能表捷徑：%START_MENU_LNK%

rem 5. Optional Windows Auto-Start (tray standby)
if "%NO_AUTOSTART%"=="0" (
    reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "SnippingToolPlus" /t REG_SZ /d "\"%EXE%\" --tray" /f >nul
    if errorlevel 1 (
        echo [錯誤] 無法註冊開機自動啟動。
        goto :fail
    )
    echo 已註冊開機自動背景待命（可隨時於程式內設定關閉）。
)

rem 6. Launch
if "%NO_LAUNCH%"=="0" (
    start "" /D "%EXE_DIR%" "%EXE%"
    echo 已啟動剪取工具 Plus！隨時按 Alt + Shift + S 即可開始截圖或 60fps 錄影。
)

endlocal
exit /b 0

:usage
echo 用法：%~nx0 [-NoAutoStart] [-NoLaunch] [-NoPause]
echo.
echo   -NoAutoStart   不註冊開機自動於背景系統匣待命
echo   -NoLaunch      安裝完成後不自動啟動程式
echo   -NoPause       發生錯誤時不暫停等待按鍵
endlocal
exit /b 0

:usage_error
echo 用法：%~nx0 [-NoAutoStart] [-NoLaunch] [-NoPause]
goto :fail

:fail
if "%NO_PAUSE%"=="0" pause
endlocal
exit /b 1
