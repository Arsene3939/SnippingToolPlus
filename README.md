# 剪取工具 Plus (Snipping Tool Plus)

專為 Windows 11 打造的獨立 **60 / 120 FPS 螢幕錄影、逐幀剪輯與快速標記截圖工具**。
介面與操作流程嚴格對齊原生 Windows 11 剪取工具（Dark Fluent Design），且完全獨立運作、不干擾系統原版 `Win + Shift + S`。

---

## 主要功能

- **原版同款雙模式擷取（預設全域快捷鍵 `Alt + Shift + S`）**：
  - **📷 截圖模式**：支援 `矩形`、`視窗`、`全螢幕`、`任意形狀`；內建原版同款 **「快速標記」**（開啟後可在選取框內原地畫筆、螢光筆、橡皮擦、矩形/橢圓/直線/箭頭形狀、復原/重做，並提供 `擷取` / `儲存到` / `僅複製`；關閉時放開滑鼠立即複製＋存檔）。
  - **🎥 螢幕錄影模式**：支援 **30 / 60 / 120 FPS**，優先使用 DXGI Desktop Duplication (`ddagrab`) + NVIDIA NVENC 硬體加速（無 NVIDIA 顯示卡自動降級 `libx264`；跨螢幕自動降級 `gdigrab`），搭配 WASAPI 系統音訊與麥克風即時混音、暫停/繼續無損合併與防錄入紅框。
- **精準逐幀播放與非破壞性剪輯**：
  - 雙向突發解碼 LRU 快取，連續前進／倒退單幀步進 `< 1ms` 零延遲。
  - 懸浮圓角 Acrylic 播放與剪輯控制條、膠捲縮圖軌、起點/終點 `-1F` / `+1F` 微調。
  - **非破壞性重剪**：對已修剪影片再次按「剪輯」時會切回最一開始的原始錄影檔並保留上次修剪範圍。
- **影片預覽無失真縮放**：支援 `100% ~ 500%` 非破壞性預覽縮放（`Ctrl+滾輪` 以游標為中心縮放、`Ctrl++`/`Ctrl+-`/`Ctrl+0`、雙擊快速 `200%`/`100%` 切換、放大後左鍵拖曳平移），高解析度（2K/4K）影片放大暫停時自動升級為 100% 原生解析度影格，確保清晰不失真。
- **自訂影片輸出倍速**：`0.5x` / `1x` / `1.5x` / `2x` 快捷與 `0.1x ~ 100.0x` 自訂（影音同步且保留音訊原音高）。
- **輸出檔案總大小上限**：提供 **無上限 / 20 MB / 50 MB / 95 MB** 快捷預設與自訂 MB，透過 2-Pass `libx264` 精準控管碼率並驗證檔案嚴格不超過上限。
- **原版體驗細節對齊**：自動遷移本機 Windows 原版剪取工具偏好設定、開機靜默背景待命、單一實例喚醒、以及原版同款「是否要儲存您的作業？」未儲存變更提醒對話框。

---

## 系統需求與相依性

- **作業系統**：Windows 10 (2004+) 或 Windows 11 (x64)
- **編譯／執行環境**：[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（x64）
- **媒體處理引擎**：[FFmpeg](https://ffmpeg.org/)（需包含 `ffmpeg.exe` 與 `ffprobe.exe`，放入系統 `PATH` 或執行檔同目錄的 `tools\` 資料夾內）

### 快速安裝相依性（命令提示字元 / PowerShell）

```bat
winget install Microsoft.DotNet.SDK.8
winget install Gyan.FFmpeg
```

> 安裝完成後請**重新開啟一個新的終端機視窗**，讓 `dotnet` 與 `ffmpeg` 的 `PATH` 環境變數生效。

---

## 安裝與啟動步驟

### 方式一：一鍵編譯並安裝（推薦）

```bat
git clone https://github.com/Arsene3939/SnippingToolPlus.git
cd SnippingToolPlus
install.bat
```

（或直接雙擊資料夾內的 `install.bat` 執行。）

`install.bat` 會自動完成：
1. 檢查 `.NET 8 SDK` 與 `FFmpeg`
2. 編譯 Release 執行檔
3. 建立開始功能表捷徑「**剪取工具 Plus**」
4. 註冊開機自動於背景系統匣待命（若不想自動啟動可加 `-NoAutoStart` 參數，亦可事後於程式內設定關閉）
5. 立即啟動程式

### 方式二：手動編譯與執行

```powershell
dotnet build .\SnippingToolPlus.csproj -c Release
.\Launch-SnippingToolPlus.bat
```

若不想把 FFmpeg 加到全域 `PATH`，也可直接將 `ffmpeg.exe`、`ffprobe.exe`（及對應 DLL）放到編譯輸出目錄下的 `tools\` 資料夾，或設定環境變數 `FFMPEG_BIN_DIR` 指向 FFmpeg 的 `bin` 目錄。

---

## 快捷鍵一覽

| 快捷鍵 | 適用畫面 | 功能 |
| :--- | :--- | :--- |
| `Alt + Shift + S` | 全域（任何畫面） | 啟動截圖／錄影選取遮罩（可於設定切換為 `Win+Alt+S` / `Ctrl+Shift+R`） |
| `Ctrl + E` | 截圖遮罩 | 開關「快速標記」模式 |
| `Ctrl + Enter` / `Ctrl + S` / `Ctrl + C` | 快速標記 | 擷取 / 儲存到 / 僅複製 |
| `Ctrl + Z` / `Ctrl + Y` | 快速標記 / 截圖標註 | 復原 / 重做 |
| `Space` | 影片播放 / 剪輯 | 播放 / 暫停 |
| `,` / `←` 與 `.` / `→` | 影片播放 / 剪輯 | 上一幀 / 下一幀（按住 `Shift` 跳 10 幀） |
| `T` | 影片播放 / 剪輯 | 進入 / 離開剪輯模式（`Esc` 取消剪輯） |
| `[` / `]` | 剪輯模式 | 將目前幀設為剪輯起點 / 終點 |
| `Ctrl + N` / `O` / `S` / `C` | 主視窗 | 新增 / 開啟檔案 / 另存新檔 / 複製 |
| `M` | 影片播放 / 剪輯 | 靜音切換 |
| `Esc` / `Alt + ←` | 設定頁 | 返回主畫面 |

---

## 解除安裝

1. 從系統匣右鍵點「**結束**」關閉程式（或在設定中關閉「登入 Windows 時自動於背景待命」）。
2. 刪除開始功能表捷徑 `%APPDATA%\Microsoft\Windows\Start Menu\Programs\剪取工具 Plus.lnk`。
3. 刪除本專案資料夾；若要連同偏好設定一併清除，刪除 `%LOCALAPPDATA%\SnippingToolPlus`。
