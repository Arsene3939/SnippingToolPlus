#Requires -Version 5.1
param(
    [switch]$NoAutoStart,
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"
$projDir = $PSScriptRoot
$csproj = Join-Path $projDir "SnippingToolPlus.csproj"

Write-Host "=== 剪取工具 Plus (SnippingToolPlus) 安裝腳本 ===" -ForegroundColor Cyan

# 1. Check .NET 8 SDK
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Error "找不到 dotnet CLI。請先執行：winget install Microsoft.DotNet.SDK.8"
}
$sdks = & dotnet --list-sdks
if (-not ($sdks -match '^8\.')) {
    Write-Warning "未偵測到 .NET 8 SDK，建議執行：winget install Microsoft.DotNet.SDK.8"
}

# 2. Check FFmpeg / FFprobe
$hasFfmpeg = [bool](Get-Command ffmpeg -ErrorAction SilentlyContinue)
$hasFfprobe = [bool](Get-Command ffprobe -ErrorAction SilentlyContinue)
if (-not ($hasFfmpeg -and $hasFfprobe)) {
    Write-Warning "系統 PATH 中找不到 ffmpeg / ffprobe！錄影與剪輯功能需要 FFmpeg。"
    Write-Host "請先執行：winget install Gyan.FFmpeg  （安裝後請重開終端機再執行本腳本）" -ForegroundColor Yellow
}

# 3. Build Release
Write-Host "正在編譯 Release 版本..." -ForegroundColor Green
& dotnet build $csproj -c Release --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "編譯失敗，請檢查上方錯誤訊息。"
}

$exe = Join-Path $projDir "bin\Release\net8.0-windows10.0.22621.0\SnippingToolPlus.exe"
if (-not (Test-Path $exe)) {
    Write-Error "找不到編譯輸出檔：$exe"
}

# 4. Create Start Menu Shortcut
$startMenuLnk = Join-Path ([Environment]::GetFolderPath("Programs")) "剪取工具 Plus.lnk"
$ws = New-Object -ComObject WScript.Shell
$sc = $ws.CreateShortcut($startMenuLnk)
$sc.TargetPath = $exe
$sc.WorkingDirectory = Split-Path $exe
$sc.Description = "剪取工具 Plus — 60fps 螢幕錄影、逐幀剪輯與快速標記截圖 (Alt+Shift+S)"
$sc.Save()
Write-Host "已建立開始功能表捷徑：$startMenuLnk" -ForegroundColor Green

# 5. Optional Windows Auto-Start (tray standby)
if (-not $NoAutoStart) {
    Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "SnippingToolPlus" -Value "`"$exe`" --tray"
    Write-Host "已註冊開機自動背景待命（可隨時於程式內設定關閉）。" -ForegroundColor Green
}

# 6. Launch
if (-not $NoLaunch) {
    Start-Process -FilePath $exe
    Write-Host "已啟動剪取工具 Plus！隨時按 Alt + Shift + S 即可開始截圖或 60fps 錄影。" -ForegroundColor Cyan
}
