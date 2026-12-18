using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using Forms = System.Windows.Forms;
using SnippingToolPlus.Services;
using SnippingToolPlus.Views;

namespace SnippingToolPlus;

public partial class App : Application
{
    private const string MutexName = "Local\\SnippingToolPlus_SingleInstance_v1";
    private const string IpcPipeName = "SnippingToolPlus_IPC_v1";

    private Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _ipcCts;
    private GlobalHotkeyService? _hotkey;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripItem? _trayCaptureMenuItem;
    private MainWindow? _mainWindow;
    private ScreenRecorderService? _activeRecorder;
    private RecordingBarWindow? _activeRecordingBar;
    private bool _isCapturingOrRecording;
    private string? _lastBackgroundScreenshotPath;

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            if (args.Exception is OperationCanceledException)
            {
                args.Handled = true;
            }
        };

        bool startCaptureImmediately = e.Args.Any(a =>
            a.Equals("--capture", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-c", StringComparison.OrdinalIgnoreCase));

        bool startMinimized = e.Args.Any(a =>
            a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        // Single-instance check (matches native Snipping Tool behavior: never spawns duplicate tray daemons)
        _singleInstanceMutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            TrySignalExistingInstance(startCaptureImmediately ? "CAPTURE" : (startMinimized ? "PING" : "SHOW"));
            Shutdown();
            return;
        }

        SettingsService.Load();
        _ = Task.Run(() => FfmpegLocator.Initialize());
        _ = Task.Run(() => SettingsService.CleanupOldTempRecordings());

        // Sync Windows auto-start registration with user preference.
        // On first launch (settings.json just created), respect an explicit -NoAutoStart installation
        // where the Run registry entry was intentionally omitted.
        if (SettingsService.WasCreatedOnLoad && !SettingsService.IsAutoStartRegistered())
        {
            SettingsService.Current.StartWithWindows = false;
            SettingsService.Save();
        }
        else if (SettingsService.Current.StartWithWindows && !SettingsService.IsAutoStartRegistered())
        {
            SettingsService.SetAutoStart(true);
        }

        StartIpcServer();
        SetupTrayIcon();
        bool hotkeyOk = SetupGlobalHotkey();

        if (!hotkeyOk && _trayIcon != null)
        {
            _trayIcon.ShowBalloonTip(
                4000,
                "剪取工具 Plus",
                $"快捷鍵 {SettingsService.Current.HotkeyDisplay} 已被其他程式佔用，請於設定中切換其他快捷鍵。",
                Forms.ToolTipIcon.Warning);
        }

        if (startCaptureImmediately)
        {
            StartNewCaptureFlow();
        }
        else if (!startMinimized)
        {
            ShowMainWindow();
        }
    }

    private void StartIpcServer()
    {
        _ipcCts = new CancellationTokenSource();
        var ct = _ipcCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        IpcPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var cmd = (await reader.ReadToEndAsync(ct)).Trim();
                    if (cmd == "CAPTURE")
                        Dispatcher.Invoke(StartNewCaptureFlow);
                    else if (cmd == "SHOW")
                        Dispatcher.Invoke(ShowMainWindow);
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    try { await Task.Delay(100, ct); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, ct);
    }

    private static void TrySignalExistingInstance(string command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", IpcPipeName, PipeDirection.Out);
            client.Connect(800);
            var bytes = Encoding.UTF8.GetBytes(command);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch { }
    }

    public bool SetupGlobalHotkey()
    {
        _hotkey ??= new GlobalHotkeyService();
        _hotkey.HotkeyPressed -= OnHotkeyPressed;
        _hotkey.HotkeyPressed += OnHotkeyPressed;

        var s = SettingsService.Current;
        return _hotkey.Register(s.HotkeyModifiers, s.HotkeyVirtualKey);
    }

    private void OnHotkeyPressed()
    {
        Dispatcher.Invoke(StartNewCaptureFlow);
    }

    public async void StartNewCaptureFlow()
    {
        if (_isCapturingOrRecording) return;
        _isCapturingOrRecording = true;

        bool mainWasVisible = _mainWindow?.IsVisible == true;
        bool handedOffToRecording = false;
        try
        {
            // Match native Snipping Tool: if MainWindow is currently open with unsaved edits, confirm before overwriting!
            if (mainWasVisible && _mainWindow != null && _mainWindow.HasActiveUnsavedChanges())
            {
                bool proceed = await _mainWindow.ConfirmUnsavedChangesAsync();
                if (!proceed) return;
            }

            _mainWindow?.CancelIdleMemoryTrim();

            if (mainWasVisible)
            {
                _mainWindow!.Hide();
                // Wait 2 DWM VSync frames (~16-33ms) so MainWindow is fully removed from composition before screen capture.
                await Task.Run(() =>
                {
                    try
                    {
                        if (DwmFlush() != 0 || DwmFlush() != 0)
                            Thread.Sleep(32);
                    }
                    catch
                    {
                        Thread.Sleep(32);
                    }
                });
            }

            Bitmap? frozenBmp = null;
            MonitorService.RECT bounds;
            if (SettingsService.Current.IsRecordingMode)
            {
                bounds = MonitorService.GetVirtualScreenPhysicalBounds();
            }
            else
            {
                (frozenBmp, bounds) = ScreenshotService.CaptureVirtualScreen();
            }

            CaptureOverlayWindow? overlay;
            try
            {
                overlay = new CaptureOverlayWindow(frozenBmp, bounds);
            }
            catch
            {
                frozenBmp?.Dispose();
                throw;
            }

            bool? ok = overlay.ShowDialog();
            string? extractedText = overlay.ExtractedTextResult;
            string? pickedColor = overlay.PickedColorResult;
            var capturedScreenshot = overlay.CapturedScreenshot;
            var screenshotAction = overlay.ScreenshotAction;
            var resultConfig = overlay.ResultConfig;
            var toolbarPos = overlay.ToolbarScreenDipPos;
            overlay = null; // Allow overlay visual tree to be collected immediately

            if (ok != true)
            {
                if (mainWasVisible) ShowMainWindow();
                return;
            }

            // Branch 0: Text Extractor / Color Picker direct copy!
            if (!string.IsNullOrEmpty(extractedText))
            {
                if (mainWasVisible) ShowMainWindow();
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                    _trayIcon?.ShowBalloonTip(2200, "剪取工具 Plus", "已複製擷取文字至剪貼簿", Forms.ToolTipIcon.Info));
                return;
            }
            if (!string.IsNullOrEmpty(pickedColor))
            {
                if (mainWasVisible) ShowMainWindow();
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                    _trayIcon?.ShowBalloonTip(2200, "剪取工具 Plus", $"已複製色碼 {pickedColor} 至剪貼簿", Forms.ToolTipIcon.Info));
                return;
            }

            // Branch 1: Screenshot captured!
            if (capturedScreenshot != null)
            {
                HandleScreenshotCompleted(capturedScreenshot, screenshotAction, mainWasVisible);
                return;
            }

            // Branch 2: Video recording confirmed!
            if (resultConfig != null)
            {
                handedOffToRecording = true;
                _ = BeginRecordingAsync(resultConfig, toolbarPos, mainWasVisible);
            }
        }
        catch (Exception ex)
        {
            if (mainWasVisible) ShowMainWindow();
            MessageBox.Show($"無法完成擷取流程：{ex.Message}", "剪取工具 Plus", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (!handedOffToRecording)
                _isCapturingOrRecording = false;
        }
    }

    private void HandleScreenshotCompleted(System.Windows.Media.Imaging.BitmapSource bmp, ScreenshotCompletionAction action, bool mainWasVisible)
    {
        var s = SettingsService.Current;

        if (action == ScreenshotCompletionAction.CopyOnly)
        {
            // "僅複製": copy to clipboard only, no auto-save, stay unobtrusive
            ScreenshotService.CopyImageToClipboard(bmp);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                _trayIcon?.ShowBalloonTip(2000, "剪取工具 Plus", "已複製截圖至剪貼簿", Forms.ToolTipIcon.Info));
            if (mainWasVisible) ShowMainWindow();
            return;
        }

        if (action == ScreenshotCompletionAction.SaveTo)
        {
            // "儲存到": open SaveFileDialog immediately
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "儲存截圖",
                Filter = "PNG 圖片 (*.png)|*.png",
                FileName = $"螢幕擷取畫面_{DateTime.Now:yyyyMMdd_HHmmss}.png",
                InitialDirectory = Directory.Exists(s.LastSaveAsFolder) ? s.LastSaveAsFolder : s.AutoSaveScreenshotsFolder
            };
            if (dlg.ShowDialog() == true)
            {
                ScreenshotService.SavePng(bmp, dlg.FileName);
                s.LastSaveAsFolder = Path.GetDirectoryName(dlg.FileName) ?? s.LastSaveAsFolder;
                SettingsService.Save();
                if (s.AutoCopyScreenshots) ScreenshotService.CopyImageToClipboard(bmp);
                if (mainWasVisible)
                {
                    _mainWindow?.LoadCapturedScreenshot(bmp, isFreshCapture: false, existingPath: dlg.FileName);
                }
                else
                {
                    _lastBackgroundScreenshotPath = dlg.FileName;
                    _mainWindow?.SetDeferredScreenshotPath(dlg.FileName);
                }
                string savedName = Path.GetFileName(dlg.FileName);
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                    _trayIcon?.ShowBalloonTip(2200, "剪取工具 Plus", $"已儲存至 {savedName}", Forms.ToolTipIcon.Info));
            }
            if (mainWasVisible) ShowMainWindow();
            return;
        }

        // ScreenshotCompletionAction.Capture (direct snip when Quick Markup OFF, or "擷取" in Quick Markup)
        if (mainWasVisible)
        {
            ShowMainWindow(skipRehydrate: true);
            _mainWindow!.LoadCapturedScreenshot(bmp, isFreshCapture: true);
        }
        else
        {
            // Running quietly in tray: copy & auto-save without pinning bitmaps in a hidden MainWindow.
            string? savedPath = null;
            if (s.AutoSaveScreenshots)
            {
                try
                {
                    var dir = s.AutoSaveScreenshotsFolder;
                    Directory.CreateDirectory(dir);
                    var dest = Path.Combine(dir, $"螢幕擷取畫面 {DateTime.Now:yyyy-MM-dd HHmmss}.png");
                    ScreenshotService.SavePng(bmp, dest);
                    savedPath = dest;
                }
                catch { }
            }
            if (s.AutoCopyScreenshots)
            {
                ScreenshotService.CopyImageToClipboard(bmp);
            }
            if (!string.IsNullOrEmpty(savedPath))
            {
                _lastBackgroundScreenshotPath = savedPath;
                _mainWindow?.SetDeferredScreenshotPath(savedPath);
            }

            string msg = (s.AutoCopyScreenshots, s.AutoSaveScreenshots) switch
            {
                (true, true) => "截圖已複製至剪貼簿並自動儲存",
                (true, false) => "截圖已複製至剪貼簿",
                (false, true) => "截圖已自動儲存",
                _ => "截圖完成"
            };
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                _trayIcon?.ShowBalloonTip(2000, "剪取工具 Plus", msg, Forms.ToolTipIcon.Info));
        }
    }

    private async Task BeginRecordingAsync(RecordingConfig config, System.Windows.Point anchorPos, bool mainWasVisible)
    {
        ScreenRecorderService? recorder = null;
        RecordingBorderWindow? border = null;
        try
        {
            recorder = new ScreenRecorderService();
            _activeRecorder = recorder;
            border = new RecordingBorderWindow(config.X, config.Y, config.Width, config.Height);
            border.Show();

            await recorder.StartAsync(config);

            var activeRecorder = recorder;
            var bar = new RecordingBarWindow(activeRecorder, config, border, anchorPos);
            _activeRecordingBar = bar;
            bar.RecordingStopped += async videoPath =>
            {
                try
                {
                    if (ReferenceEquals(_activeRecordingBar, bar)) _activeRecordingBar = null;
                    if (ReferenceEquals(_activeRecorder, activeRecorder)) _activeRecorder = null;
                    activeRecorder.Dispose();
                    _isCapturingOrRecording = false;
                    bool hasNewVideo = !string.IsNullOrEmpty(videoPath);
                    ShowMainWindow(skipRehydrate: hasNewVideo);
                    if (hasNewVideo && _mainWindow != null)
                    {
                        await _mainWindow.LoadRecordedVideoAsync(videoPath!, isFreshRecording: true);
                    }
                    else
                    {
                        MessageBox.Show(
                            $"錄影結束但未能產生最終影片檔案。若為多段合併失敗，原始分段已保留於：{SettingsService.TempRecordingsDir}",
                            "剪取工具 Plus",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                }
                catch (Exception ex)
                {
                    _isCapturingOrRecording = false;
                    MessageBox.Show($"載入錄影檔案失敗：{ex.Message}", "剪取工具 Plus", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            bar.RecordingDiscarded += () =>
            {
                if (ReferenceEquals(_activeRecordingBar, bar)) _activeRecordingBar = null;
                if (ReferenceEquals(_activeRecorder, activeRecorder)) _activeRecorder = null;
                activeRecorder.Dispose();
                _isCapturingOrRecording = false;
                // Match native Snipping Tool: if invoked from background via hotkey, stay quietly in background on discard
                if (mainWasVisible) ShowMainWindow();
            };
            bar.Show();
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_activeRecorder, recorder)) _activeRecorder = null;
            _activeRecordingBar = null;
            try { border?.Close(); } catch { }
            try { recorder?.Dispose(); } catch { }
            _isCapturingOrRecording = false;
            MessageBox.Show($"無法啟動錄影：{ex.Message}", "剪取工具 Plus", MessageBoxButton.OK, MessageBoxImage.Error);
            if (mainWasVisible) ShowMainWindow();
        }
    }

    public void ShowMainWindow() => ShowMainWindow(skipRehydrate: false);

    public void ShowMainWindow(bool skipRehydrate)
    {
        bool created = false;
        if (_mainWindow == null)
        {
            _mainWindow = new MainWindow();
            MainWindow = _mainWindow;
            created = true;
        }
        if (skipRehydrate)
        {
            _lastBackgroundScreenshotPath = null;
            _mainWindow.CancelPendingRehydrate();
        }
        else if (created && !string.IsNullOrEmpty(_lastBackgroundScreenshotPath) && File.Exists(_lastBackgroundScreenshotPath))
        {
            _mainWindow.SetDeferredScreenshotPath(_lastBackgroundScreenshotPath);
            _lastBackgroundScreenshotPath = null;
        }
        _mainWindow.SyncSettingsUi();
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
        if (!skipRehydrate)
        {
            _mainWindow.RehydrateOnShow();
        }
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Text = $"剪取工具 Plus ({SettingsService.Current.HotkeyDisplay})",
            Icon = CreateAppIcon(),
            Visible = true
        };

        var menu = new Forms.ContextMenuStrip();
        _trayCaptureMenuItem = menu.Items.Add($"新增擷取 / 錄製 ({SettingsService.Current.HotkeyDisplay})", null, (_, _) => Dispatcher.Invoke(StartNewCaptureFlow));
        menu.Items.Add("開啟剪取工具 Plus", null, (_, _) => Dispatcher.Invoke(ShowMainWindow));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("結束", null, async (_, _) => await Dispatcher.InvokeAsync(async () =>
        {
            if (_mainWindow != null && _mainWindow.HasActiveUnsavedChanges())
            {
                if (!await _mainWindow.ConfirmUnsavedChangesAsync()) return;
            }
            ExitApplication();
        }));
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowMainWindow);
    }

    public void UpdateTrayTooltip()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Text = $"剪取工具 Plus ({SettingsService.Current.HotkeyDisplay})";
        }
        if (_trayCaptureMenuItem != null)
        {
            _trayCaptureMenuItem.Text = $"新增擷取 / 錄製 ({SettingsService.Current.HotkeyDisplay})";
        }
    }

    public void ExitApplication()
    {
        try { _ipcCts?.Cancel(); } catch { }
        var activeBar = _activeRecordingBar;
        var activeRec = _activeRecorder;
        _activeRecordingBar = null;
        _activeRecorder = null;
        if (activeBar != null)
        {
            try { activeBar.ForceCloseForShutdown(); } catch { }
        }
        if (activeRec != null)
        {
            try { activeRec.Dispose(); } catch { }
        }
        _isCapturingOrRecording = false;
        _mainWindow?.DisposeResources();
        OcrService.ReleaseIdleResources();
        _hotkey?.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            var menu = _trayIcon.ContextMenuStrip;
            var icon = _trayIcon.Icon;
            _trayIcon.ContextMenuStrip = null;
            _trayIcon.Icon = null;
            _trayIcon.Dispose();
            menu?.Dispose();
            icon?.Dispose();
            _trayCaptureMenuItem = null;
            _trayIcon = null;
        }
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }
        Shutdown();
    }

    private static Icon CreateAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using var bg = new SolidBrush(Color.FromArgb(255, 32, 32, 32));
        using var accent = new Pen(Color.FromArgb(255, 96, 205, 255), 2.5f);
        using var red = new SolidBrush(Color.FromArgb(255, 255, 77, 77));
        g.FillEllipse(bg, 2, 2, 28, 28);
        g.DrawEllipse(accent, 3, 3, 26, 26);
        g.FillEllipse(red, 10, 10, 12, 12);
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
