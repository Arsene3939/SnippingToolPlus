using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SnippingToolPlus.Models;
using SnippingToolPlus.Services;

namespace SnippingToolPlus.Views;

public partial class MainWindow : Window
{
    private enum TimelineDragMode { None, Playhead, LeftHandle, RightHandle }
    private record InkHistoryStep(Stroke[] Added, Stroke[] Removed);

    private readonly FrameCacheService _frameCache = new();
    private readonly DispatcherTimer _playbackTimer;
    private readonly DispatcherTimer _toastTimer;

    private VideoInfo? _videoInfo;              // Info of whichever video is currently active in player/cache
    private string _currentVideoPath = "";      // Path currently loaded in player/cache

    // Non-destructive trimming state (matches native Snipping Tool's OriginalVideoSource behavior!)
    private string _originalVideoPath = "";     // Always stays on the untrimmed source recording/file
    private VideoInfo? _originalVideoInfo;
    private string _activePlaybackPath = "";    // Latest applied trimmed video (or original if never trimmed)
    private int _lastAppliedStartFrame;
    private int _lastAppliedEndFrame;
    private double _lastAppliedSpeed = 1.0;
    private double _lastAppliedMaxSizeMb = 0.0;
    private bool _hasUnsavedVideoEdits;
    private bool _hasUnsavedScreenshotEdits;
    private TaskCompletionSource<string>? _unsavedDialogTcs;

    private BitmapSource? _currentScreenshot;
    private string _currentScreenshotPath = "";
    private bool _isShowingScreenshot;
    private Color _penColor = Color.FromRgb(0xFF, 0x3B, 0x30);
    private Color _hiColor = Color.FromRgb(0xFF, 0xD6, 0x0A);
    private bool _isReplayingInkHistory;
    private readonly Stack<InkHistoryStep> _inkUndoStack = new();
    private readonly Stack<InkHistoryStep> _inkRedoStack = new();
    private InkHistoryStep? _savedInkAnchor;
    private bool _isPlaying;
    private bool _isMuted;
    private bool _isTrimMode;
    private bool _updatingUi;

    private int _currentFrame;
    private int _trimStartFrame;
    private int _trimEndFrame;

    private double _exportSpeed = 1.0;
    private double _maxSizeMb = 0.0;

    private TimelineDragMode _dragMode = TimelineDragMode.None;
    private CancellationTokenSource? _frameLoadCts;
    private CancellationTokenSource? _filmstripCts;
    private CancellationTokenSource? _exportCts;

    private const double HandleWidth = 11.0;

    public MainWindow()
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            WindowStyleHelper.ApplyWindows11Chrome(this, darkMode: SettingsService.Current.DarkMode);
        };

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _playbackTimer.Tick += PlaybackTimer_Tick;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _toastTimer.Tick += (_, _) => { ToastBanner.Visibility = Visibility.Collapsed; _toastTimer.Stop(); };

        ApplyInkTool("Pen");
        ScreenshotInkCanvas.Strokes.StrokesChanged += (_, args) =>
        {
            if (!_isShowingScreenshot || _updatingUi) return;
            if (!_isReplayingInkHistory && (args.Added.Count > 0 || args.Removed.Count > 0))
            {
                _inkUndoStack.Push(new InkHistoryStep(args.Added.ToArray(), args.Removed.ToArray()));
                _inkRedoStack.Clear();
                UpdateInkUndoRedoButtons();
                UpdateUnsavedScreenshotState();
            }
        };
        SyncSettingsUi();
    }

    private void SyncSettingsUi()
    {
        _updatingUi = true;
        var s = SettingsService.Current;

        // Sync top CommandBar CaptureModeToggleSwitch [📷|🎥] & ComboBoxes
        MainCameraBg.Visibility = s.IsRecordingMode ? Visibility.Collapsed : Visibility.Visible;
        MainCameraInd.Visibility = s.IsRecordingMode ? Visibility.Collapsed : Visibility.Visible;
        MainVideoBg.Visibility = s.IsRecordingMode ? Visibility.Visible : Visibility.Collapsed;
        MainVideoInd.Visibility = s.IsRecordingMode ? Visibility.Visible : Visibility.Collapsed;
        MainModeFreeformItem.Visibility = s.IsRecordingMode ? Visibility.Collapsed : Visibility.Visible;
        FpsComboBox.Visibility = s.IsRecordingMode ? Visibility.Visible : Visibility.Collapsed;
        if (s.IsRecordingMode && s.CaptureMode == 3) s.CaptureMode = 0;

        SelectComboByTag(SnippingModeComboBox, s.CaptureMode.ToString());
        SelectComboByTag(SnipDelayComboBox, s.CountdownSeconds.ToString());
        SelectComboByTag(FpsComboBox, s.TargetFps.ToString());

        // Sync landing tip keycaps
        var parts = s.HotkeyDisplay.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length == 3)
        {
            TipKey1.Text = parts[0];
            TipKey2.Text = parts[1];
            TipKey3.Text = parts[2];
        }
        LandingTipSuffix.Text = s.IsRecordingMode
            ? $"以開始錄製 {s.TargetFps}fps 螢幕畫面（可切換截圖）"
            : $"以開始截圖或切換 {s.TargetFps}fps 螢幕錄製";

        // Sync full-page SettingsView (Snipping + Screen Recording)
        SetAutoSaveShotChk.IsChecked = s.AutoSaveScreenshots;
        AutoSaveShotFolderSubRow.Visibility = s.AutoSaveScreenshots ? Visibility.Visible : Visibility.Collapsed;
        SetAutoSaveShotPathText.Text = s.AutoSaveScreenshotsFolder;
        SetAutoCopyShotChk.IsChecked = s.AutoCopyScreenshots;
        SetAskSaveShotChk.IsChecked = s.ConfirmUnsavedScreenshotChanges;

        SelectComboByTag(SetFpsComboBox, s.TargetFps.ToString());
        SetAutoSaveChk.IsChecked = s.AutoSaveRecordings;
        AutoSaveFolderSubRow.Visibility = s.AutoSaveRecordings ? Visibility.Visible : Visibility.Collapsed;
        SetAutoSavePathText.Text = s.AutoSaveFolder;
        SetAutoCopyChk.IsChecked = s.AutoCopyRecordingToClipboard;
        SetAskSaveRecChk.IsChecked = s.ConfirmUnsavedRecordingChanges;
        SetSysAudioChk.IsChecked = s.IncludeSystemAudioByDefault;
        SetMicChk.IsChecked = s.IncludeMicrophoneByDefault;
        SetCursorChk.IsChecked = s.IncludeCursorInRecording;
        SetHwEncChk.IsChecked = s.PreferHardwareEncoding;
        SetStartWithWindowsChk.IsChecked = s.StartWithWindows;

        string hkTag = s.HotkeyDisplay switch
        {
            "Ctrl + Shift + R" => "CtrlShiftR",
            "Win + Alt + S" => "WinAltS",
            _ => "AltShiftS"
        };
        SelectComboByTag(SetHotkeyComboBox, hkTag);

        MigrationStatusText.Text = string.IsNullOrWhiteSpace(s.MigrationNote)
            ? "尚未偵測到原版設定記錄"
            : s.MigrationNote;

        _updatingUi = false;
    }

    private static void SelectComboByTag(ComboBox cb, string tag)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                cb.SelectedItem = item;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    public void LoadCapturedScreenshot(BitmapSource bmp, bool isFreshCapture, string? existingPath = null)
    {
        SettingsFullPage.Visibility = Visibility.Collapsed;
        MainContentPage.Visibility = Visibility.Visible;

        StopPlaybackInternal();
        VideoPlayer.Source = null;

        _isShowingScreenshot = true;
        _currentScreenshot = bmp;
        _currentScreenshotPath = existingPath ?? "";

        if (isFreshCapture && SettingsService.Current.AutoSaveScreenshots)
        {
            try
            {
                var dir = SettingsService.Current.AutoSaveScreenshotsFolder;
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, $"螢幕擷取畫面 {DateTime.Now:yyyy-MM-dd HHmmss}.png");
                ScreenshotService.SavePng(bmp, dest);
                _currentScreenshotPath = dest;
            }
            catch { }
        }

        if (isFreshCapture && SettingsService.Current.AutoCopyScreenshots)
        {
            ScreenshotService.CopyImageToClipboard(bmp);
        }

        ScreenshotImage.Source = bmp;
        _updatingUi = true;
        ScreenshotInkCanvas.Strokes.Clear();
        _inkUndoStack.Clear();
        _inkRedoStack.Clear();
        _savedInkAnchor = null;
        UpdateInkUndoRedoButtons();
        _updatingUi = false;
        _hasUnsavedScreenshotEdits = false;
        _hasUnsavedVideoEdits = false;
        ScreenshotInfoHudText.Text = $"{bmp.PixelWidth}×{bmp.PixelHeight} · PNG";

        InitialViewPanel.Visibility = Visibility.Collapsed;
        VideoStageGrid.Visibility = Visibility.Collapsed;
        ScreenshotStageGrid.Visibility = Visibility.Visible;
        AnnotationToolbar.Visibility = Visibility.Visible;

        TrimBtnDivider.Visibility = Visibility.Collapsed;
        TrimButton.Visibility = Visibility.Collapsed;
        SaveButton.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Visible;
        MenuShowCurrentFile.IsEnabled = !string.IsNullOrEmpty(_currentScreenshotPath) && File.Exists(_currentScreenshotPath);
        PlaybackCommandBar.Visibility = Visibility.Visible;
        TrimCommandBar.Visibility = Visibility.Collapsed;

        SyncSettingsUi();
        if (isFreshCapture)
        {
            ShowToast(SettingsService.Current.AutoCopyScreenshots ? "已截圖並複製至剪貼簿" : "截圖完成");
        }
    }

    private BitmapSource RenderAnnotatedScreenshot()
    {
        if (_currentScreenshot == null) throw new InvalidOperationException("No screenshot loaded.");
        if (ScreenshotInkCanvas.Strokes.Count == 0) return _currentScreenshot;

        int w = _currentScreenshot.PixelWidth;
        int h = _currentScreenshot.PixelHeight;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(_currentScreenshot, new Rect(0, 0, w, h));
            double sx = ScreenshotImage.ActualWidth > 0 ? w / ScreenshotImage.ActualWidth : 1.0;
            double sy = ScreenshotImage.ActualHeight > 0 ? h / ScreenshotImage.ActualHeight : 1.0;
            dc.PushTransform(new ScaleTransform(sx, sy));
            ScreenshotInkCanvas.Strokes.Draw(dc);
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public async Task LoadRecordedVideoAsync(string path, bool isFreshRecording)
    {
        if (!File.Exists(path)) return;

        // Close Settings & Screenshot view if open
        SettingsFullPage.Visibility = Visibility.Collapsed;
        MainContentPage.Visibility = Visibility.Visible;
        _isShowingScreenshot = false;
        ScreenshotStageGrid.Visibility = Visibility.Collapsed;
        AnnotationToolbar.Visibility = Visibility.Collapsed;

        StopPlaybackInternal();
        VideoPlayer.Source = null;

        string activePath = path;
        if (isFreshRecording && SettingsService.Current.AutoSaveRecordings)
        {
            try
            {
                var dir = SettingsService.Current.AutoSaveFolder;
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, $"螢幕錄製 {DateTime.Now:yyyy-MM-dd HHmmss}.mp4");
                File.Copy(path, dest, overwrite: true);
                activePath = dest;
            }
            catch { }
        }

        _originalVideoPath = activePath;
        _originalVideoInfo = await FrameCacheService.ProbeAsync(activePath);
        _activePlaybackPath = activePath;
        _lastAppliedStartFrame = 0;
        _lastAppliedEndFrame = Math.Max(0, _originalVideoInfo.TotalFrames - 1);
        _lastAppliedSpeed = 1.0;
        _lastAppliedMaxSizeMb = 0.0;
        _hasUnsavedVideoEdits = false;
        _hasUnsavedScreenshotEdits = false;

        await LoadVideoIntoPlayerAsync(activePath, _originalVideoInfo);

        InitialViewPanel.Visibility = Visibility.Collapsed;
        VideoStageGrid.Visibility = Visibility.Visible;
        TrimBtnDivider.Visibility = Visibility.Visible;
        TrimButton.Visibility = Visibility.Visible;
        SaveButton.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Visible;
        MenuShowCurrentFile.IsEnabled = true;

        SetTrimMode(false);
        SetSpeed(1.0);
        SetMaxSize(0);

        if (isFreshRecording && SettingsService.Current.AutoCopyRecordingToClipboard)
        {
            CopyFileToClipboard(activePath);
            ShowToast($"已錄製 ({_originalVideoInfo.Fps:F0} FPS) 並複製至剪貼簿");
        }
        else if (isFreshRecording && SettingsService.Current.AutoSaveRecordings)
        {
            ShowToast($"已自動儲存：{Path.GetFileName(activePath)}");
        }
    }

    private async Task LoadVideoIntoPlayerAsync(string path, VideoInfo? preProbed = null, int initialFrame = 0, bool loadFilmstrip = false)
    {
        StopPlaybackInternal();
        VideoPlayer.Source = null;

        _currentVideoPath = path;
        _videoInfo = preProbed ?? await FrameCacheService.ProbeAsync(path);
        _frameCache.LoadVideo(_videoInfo);

        _currentFrame = Math.Clamp(initialFrame, 0, Math.Max(0, _videoInfo.TotalFrames - 1));
        if (!_isTrimMode)
        {
            _trimStartFrame = 0;
            _trimEndFrame = Math.Max(0, _videoInfo.TotalFrames - 1);
        }

        VideoPlayer.Source = new Uri(path);
        VideoPlayer.Volume = VolumeSlider.Value;
        VideoPlayer.IsMuted = _isMuted;
        VideoPlayer.SpeedRatio = _isTrimMode ? _exportSpeed : 1.0;

        UpdateHudAndCounters();
        UpdateTimelineVisuals();
        UpdateExportEstimate();

        await ShowExactFrameAsync(_currentFrame);

        if (loadFilmstrip)
        {
            _ = LoadFilmstripAsync();
        }
    }

    private async Task LoadFilmstripAsync()
    {
        _filmstripCts?.Cancel();
        _filmstripCts = new CancellationTokenSource();
        var ct = _filmstripCts.Token;

        FilmstripGrid.Children.Clear();
        try
        {
            var thumbs = await _frameCache.GenerateFilmstripAsync(thumbCount: 14, thumbHeight: 36, ct);
            if (ct.IsCancellationRequested) return;
            FilmstripGrid.Columns = Math.Max(1, thumbs.Count);
            foreach (var bmp in thumbs)
            {
                FilmstripGrid.Children.Add(new Image
                {
                    Source = bmp,
                    Stretch = Stretch.UniformToFill,
                    SnapsToDevicePixels = true
                });
            }
        }
        catch { }
    }

    private async Task ShowExactFrameAsync(int frameIndex)
    {
        if (_videoInfo == null) return;
        _currentFrame = Math.Clamp(frameIndex, 0, Math.Max(0, _videoInfo.TotalFrames - 1));
        UpdateHudAndCounters();
        UpdateTimelineVisuals();

        var oldCts = _frameLoadCts;
        _frameLoadCts = new CancellationTokenSource();
        var ct = _frameLoadCts.Token;
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }

        if (_frameCache.TryGetCachedFrame(_currentFrame, out var cached) && cached != null)
        {
            FramePreviewImage.Source = cached;
            FramePreviewImage.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            // During active rapid mouse dragging, briefly coalesce (18ms) so we only decode the latest cursor position
            if (_dragMode != TimelineDragMode.None)
            {
                await Task.Delay(18, ct);
            }

            var bmp = await _frameCache.GetFrameAsync(_currentFrame, ct);
            if (!ct.IsCancellationRequested && bmp != null && !_isPlaying)
            {
                FramePreviewImage.Source = bmp;
                FramePreviewImage.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during rapid timeline scrubbing
        }
        catch
        {
            // Never crash UI on transient frame decode error
        }
    }

    private void StartPlaybackInternal()
    {
        if (_videoInfo == null) return;
        if (_currentFrame >= _trimEndFrame) _currentFrame = _trimStartFrame;

        VideoPlayer.SpeedRatio = _isTrimMode ? _exportSpeed : 1.0;
        VideoPlayer.Position = TimeSpan.FromSeconds(_videoInfo.FrameToTime(_currentFrame));
        FramePreviewImage.Visibility = Visibility.Collapsed;
        VideoPlayer.Play();
        _isPlaying = true;
        PlayPauseIcon.Text = "\uE769";
        _playbackTimer.Start();
    }

    private void StopPlaybackInternal()
    {
        _isPlaying = false;
        _playbackTimer.Stop();
        try { VideoPlayer.Pause(); } catch { }
        PlayPauseIcon.Text = "\uE768";
    }

    private async Task PauseAtCurrentPositionAsync()
    {
        if (!_isPlaying) return;
        var posSec = VideoPlayer.Position.TotalSeconds;
        StopPlaybackInternal();
        if (_videoInfo != null) await ShowExactFrameAsync(_videoInfo.TimeToFrame(posSec));
    }

    private async void PlaybackTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isPlaying || _videoInfo == null) return;
        int f = _videoInfo.TimeToFrame(VideoPlayer.Position.TotalSeconds);
        _currentFrame = f;

        if (_isTrimMode && f >= _trimEndFrame)
        {
            StopPlaybackInternal();
            await ShowExactFrameAsync(_trimEndFrame);
            return;
        }

        UpdateHudAndCounters();
        UpdateTimelineVisuals();
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e) => VideoPlayer.SpeedRatio = _isTrimMode ? _exportSpeed : 1.0;

    private async void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        StopPlaybackInternal();
        if (_videoInfo != null) await ShowExactFrameAsync(_isTrimMode ? _trimEndFrame : _videoInfo.TotalFrames - 1);
    }

    // ==================== TRIM MODE SWITCHING (Non-destructive OriginalVideoSource like native Snipping Tool!) ====================

    private async void EnterTrimModeBtn_Click(object sender, RoutedEventArgs e)
    {
        await EnterTrimModeAsync();
    }

    private async Task EnterTrimModeAsync()
    {
        if (string.IsNullOrEmpty(_originalVideoPath) || !File.Exists(_originalVideoPath)) return;

        StopPlaybackInternal();
        _isTrimMode = true;

        // Restore previous trim range & export settings onto the ORIGINAL untrimmed source file!
        _trimStartFrame = _lastAppliedStartFrame;
        _trimEndFrame = _lastAppliedEndFrame;
        SetSpeed(_lastAppliedSpeed);
        SetMaxSize(_lastAppliedMaxSizeMb);

        // Switch player & frame cache back to the original untrimmed source video (exact native Snipping Tool behavior)
        if (!string.Equals(_currentVideoPath, _originalVideoPath, StringComparison.OrdinalIgnoreCase))
        {
            await LoadVideoIntoPlayerAsync(_originalVideoPath, _originalVideoInfo, initialFrame: _trimStartFrame, loadFilmstrip: true);
        }
        else
        {
            if (FilmstripGrid.Children.Count == 0) _ = LoadFilmstripAsync();
            await ShowExactFrameAsync(_trimStartFrame);
        }

        SetTrimMode(true);
    }

    private bool HasPendingTrimChanges =>
        _isTrimMode && _originalVideoInfo != null &&
        (_trimStartFrame != _lastAppliedStartFrame ||
         _trimEndFrame != _lastAppliedEndFrame ||
         Math.Abs(_exportSpeed - _lastAppliedSpeed) > 0.001 ||
         Math.Abs(_maxSizeMb - _lastAppliedMaxSizeMb) > 0.001);

    public bool HasActiveUnsavedChanges(bool includePendingTrim = true)
    {
        if (_isShowingScreenshot)
            return _hasUnsavedScreenshotEdits && SettingsService.Current.ConfirmUnsavedScreenshotChanges;
        if (_videoInfo != null)
            return (_hasUnsavedVideoEdits || (includePendingTrim && HasPendingTrimChanges)) &&
                   SettingsService.Current.ConfirmUnsavedRecordingChanges;
        return false;
    }

    /// <summary>
    /// Exact native Windows 11 Snipping Tool "是否要儲存您的作業？" ContentDialog flow.
    /// Returns true if caller may proceed (saved or user chose 不要儲存), false if user clicked 取消.
    /// </summary>
    public async Task<bool> ConfirmUnsavedChangesAsync(bool onlyCheckPendingTrim = false)
    {
        bool needsPrompt = onlyCheckPendingTrim
            ? (HasPendingTrimChanges && SettingsService.Current.ConfirmUnsavedRecordingChanges)
            : HasActiveUnsavedChanges(includePendingTrim: true);

        if (!needsPrompt) return true;
        if (_unsavedDialogTcs != null) return false;

        StopPlaybackInternal();
        if (!IsVisible) Show();
        Activate();

        _unsavedDialogTcs = new TaskCompletionSource<string>();
        UnsavedDialogOverlay.Visibility = Visibility.Visible;
        UnsavedSaveBtn.Focus();

        string choice = await _unsavedDialogTcs.Task;
        UnsavedDialogOverlay.Visibility = Visibility.Collapsed;
        _unsavedDialogTcs = null;

        if (choice == "Cancel") return false;

        if (choice == "DontSave")
        {
            if (!onlyCheckPendingTrim)
            {
                _hasUnsavedVideoEdits = false;
                _hasUnsavedScreenshotEdits = false;
            }
            return true;
        }

        // choice == "Save"
        if (onlyCheckPendingTrim || (_isTrimMode && HasPendingTrimChanges))
        {
            bool exported = await ExportSaveAsInteractiveAsync();
            if (!exported) return false;
            _lastAppliedStartFrame = _trimStartFrame;
            _lastAppliedEndFrame = _trimEndFrame;
            _lastAppliedSpeed = _exportSpeed;
            _lastAppliedMaxSizeMb = _maxSizeMb;
            _hasUnsavedVideoEdits = false;
            return true;
        }

        return SaveCurrentMediaInteractive();
    }

    private void UnsavedDialogBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            _unsavedDialogTcs?.TrySetResult(tag);
        }
    }

    private async void CancelTrimBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedChangesAsync(onlyCheckPendingTrim: true)) return;
        await ExitTrimModeToActivePlaybackAsync();
    }

    private async Task ExitTrimModeToActivePlaybackAsync()
    {
        StopPlaybackInternal();
        SetTrimMode(false);

        // Return PlaybackView to the latest applied trimmed video (or original if never trimmed)
        if (!string.IsNullOrEmpty(_activePlaybackPath) && File.Exists(_activePlaybackPath) &&
            !string.Equals(_currentVideoPath, _activePlaybackPath, StringComparison.OrdinalIgnoreCase))
        {
            await LoadVideoIntoPlayerAsync(_activePlaybackPath, preProbed: null, initialFrame: 0, loadFilmstrip: false);
        }
        else if (_videoInfo != null)
        {
            _trimStartFrame = 0;
            _trimEndFrame = Math.Max(0, _videoInfo.TotalFrames - 1);
            VideoPlayer.SpeedRatio = 1.0;
            UpdateHudAndCounters();
            UpdateTimelineVisuals();
        }
    }

    private void SetTrimMode(bool enabled)
    {
        _isTrimMode = enabled;
        PlaybackCommandBar.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        TrimCommandBar.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        SlimTrackBg.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        SlimProgressFill.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        PlayheadThumb.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;

        TrimTrackBg.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        PlayheadLine.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        LeftNudgePanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        RightNudgePanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        TrimExportPill.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        UpdateHudAndCounters();
        UpdateTimelineVisuals();
        UpdateExportEstimate();
    }

    // ==================== FRAME STEPPING & TRIM HANDLES ====================

    private async Task StepFramesAsync(int delta)
    {
        if (_videoInfo == null) return;
        if (_isPlaying) StopPlaybackInternal();
        int target = Math.Clamp(_currentFrame + delta, 0, Math.Max(0, _videoInfo.TotalFrames - 1));
        await ShowExactFrameAsync(target);
    }

    private async void PlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_videoInfo == null) return;
        if (_isPlaying) await PauseAtCurrentPositionAsync();
        else StartPlaybackInternal();
    }

    private async void StepBack1Btn_Click(object sender, RoutedEventArgs e) => await StepFramesAsync(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -10 : -1);
    private async void StepForward1Btn_Click(object sender, RoutedEventArgs e) => await StepFramesAsync(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? +10 : +1);

    private async void SetInAtPlayhead_Click(object sender, RoutedEventArgs e)
    {
        if (_videoInfo == null) return;
        _trimStartFrame = Math.Clamp(_currentFrame, 0, Math.Max(0, _trimEndFrame - 1));
        UpdateExportEstimate();
        await ShowExactFrameAsync(_trimStartFrame);
    }

    private async void SetOutAtPlayhead_Click(object sender, RoutedEventArgs e)
    {
        if (_videoInfo == null) return;
        _trimEndFrame = Math.Clamp(_currentFrame, Math.Min(_trimStartFrame + 1, _videoInfo.TotalFrames - 1), _videoInfo.TotalFrames - 1);
        UpdateExportEstimate();
        await ShowExactFrameAsync(_trimEndFrame);
    }

    private async void NudgeInMinus1_Click(object sender, RoutedEventArgs e) => await NudgeTrimStartAsync(-1);
    private async void NudgeInPlus1_Click(object sender, RoutedEventArgs e) => await NudgeTrimStartAsync(+1);
    private async void NudgeOutMinus1_Click(object sender, RoutedEventArgs e) => await NudgeTrimEndAsync(-1);
    private async void NudgeOutPlus1_Click(object sender, RoutedEventArgs e) => await NudgeTrimEndAsync(+1);

    private async Task NudgeTrimStartAsync(int delta)
    {
        if (_videoInfo == null) return;
        if (_isPlaying) StopPlaybackInternal();
        _trimStartFrame = Math.Clamp(_trimStartFrame + delta, 0, Math.Max(0, _trimEndFrame - 1));
        UpdateExportEstimate();
        await ShowExactFrameAsync(_trimStartFrame);
    }

    private async Task NudgeTrimEndAsync(int delta)
    {
        if (_videoInfo == null) return;
        if (_isPlaying) StopPlaybackInternal();
        _trimEndFrame = Math.Clamp(_trimEndFrame + delta, Math.Min(_trimStartFrame + 1, _videoInfo.TotalFrames - 1), _videoInfo.TotalFrames - 1);
        UpdateExportEstimate();
        await ShowExactFrameAsync(_trimEndFrame);
    }

    // ==================== INTERACTIVE TIMELINE ====================

    private double FrameToX(int frame)
    {
        if (_videoInfo == null || _videoInfo.TotalFrames <= 1) return _isTrimMode ? HandleWidth : 7;
        double pad = _isTrimMode ? HandleWidth : 7;
        double trackW = Math.Max(1, TimelineContainer.ActualWidth - pad * 2);
        return pad + (frame / (double)(_videoInfo.TotalFrames - 1)) * trackW;
    }

    private int XToFrame(double x)
    {
        if (_videoInfo == null || _videoInfo.TotalFrames <= 1) return 0;
        double pad = _isTrimMode ? HandleWidth : 7;
        double trackW = Math.Max(1, TimelineContainer.ActualWidth - pad * 2);
        double frac = Math.Clamp((x - pad) / trackW, 0.0, 1.0);
        return (int)Math.Round(frac * (_videoInfo.TotalFrames - 1));
    }

    private void UpdateTimelineVisuals()
    {
        double w = TimelineContainer.ActualWidth;
        if (w <= 24 || _videoInfo == null) return;

        double playX = FrameToX(_currentFrame);

        if (_isTrimMode)
        {
            double leftX = FrameToX(_trimStartFrame);
            double rightX = FrameToX(_trimEndFrame);

            LeftHandle.Visibility = Visibility.Visible;
            RightHandle.Visibility = Visibility.Visible;
            TrimTopRail.Visibility = Visibility.Visible;
            TrimBottomRail.Visibility = Visibility.Visible;
            LeftDimMask.Visibility = Visibility.Visible;
            RightDimMask.Visibility = Visibility.Visible;

            Canvas.SetLeft(LeftHandle, leftX - HandleWidth);
            Canvas.SetLeft(RightHandle, rightX);

            Canvas.SetLeft(LeftDimMask, 0);
            LeftDimMask.Width = Math.Max(0, leftX - HandleWidth);

            Canvas.SetLeft(RightDimMask, rightX + HandleWidth);
            RightDimMask.Width = Math.Max(0, w - (rightX + HandleWidth));

            Canvas.SetLeft(TrimTopRail, leftX);
            TrimTopRail.Width = Math.Max(0, rightX - leftX);
            Canvas.SetLeft(TrimBottomRail, leftX);
            TrimBottomRail.Width = Math.Max(0, rightX - leftX);

            Canvas.SetLeft(PlayheadLine, playX - 1);
        }
        else
        {
            LeftHandle.Visibility = Visibility.Collapsed;
            RightHandle.Visibility = Visibility.Collapsed;
            TrimTopRail.Visibility = Visibility.Collapsed;
            TrimBottomRail.Visibility = Visibility.Collapsed;
            LeftDimMask.Visibility = Visibility.Collapsed;
            RightDimMask.Visibility = Visibility.Collapsed;

            Canvas.SetLeft(SlimProgressFill, 0);
            SlimProgressFill.Width = Math.Max(0, playX);
            Canvas.SetLeft(PlayheadThumb, playX - 7);
        }
    }

    private void TimelineContainer_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTimelineVisuals();

    private async void TimelineContainer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_videoInfo == null) return;
        if (_isPlaying) StopPlaybackInternal();

        var pos = e.GetPosition(TimelineContainer);
        if (_isTrimMode)
        {
            double lx = FrameToX(_trimStartFrame);
            double rx = FrameToX(_trimEndFrame);
            if (pos.X >= lx - HandleWidth - 6 && pos.X <= lx + 4)
            {
                _dragMode = TimelineDragMode.LeftHandle;
                TimelineContainer.CaptureMouse();
                return;
            }
            if (pos.X >= rx - 4 && pos.X <= rx + HandleWidth + 6)
            {
                _dragMode = TimelineDragMode.RightHandle;
                TimelineContainer.CaptureMouse();
                return;
            }
        }

        _dragMode = TimelineDragMode.Playhead;
        TimelineContainer.CaptureMouse();
        await ShowExactFrameAsync(XToFrame(pos.X));
    }

    private async void TimelineContainer_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragMode == TimelineDragMode.None || _videoInfo == null) return;
        int f = XToFrame(e.GetPosition(TimelineContainer).X);

        if (_dragMode == TimelineDragMode.LeftHandle)
        {
            _trimStartFrame = Math.Clamp(f, 0, Math.Max(0, _trimEndFrame - 1));
            UpdateExportEstimate();
            await ShowExactFrameAsync(_trimStartFrame);
        }
        else if (_dragMode == TimelineDragMode.RightHandle)
        {
            _trimEndFrame = Math.Clamp(f, Math.Min(_trimStartFrame + 1, _videoInfo.TotalFrames - 1), _videoInfo.TotalFrames - 1);
            UpdateExportEstimate();
            await ShowExactFrameAsync(_trimEndFrame);
        }
        else
        {
            await ShowExactFrameAsync(f);
        }
    }

    private void TimelineContainer_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode != TimelineDragMode.None)
        {
            _dragMode = TimelineDragMode.None;
            TimelineContainer.ReleaseMouseCapture();
        }
    }

    // ==================== SPEED & MAX FILE SIZE ====================

    private void SetSpeed(double speed)
    {
        _exportSpeed = Math.Clamp(speed, 0.1, 16.0);
        _updatingUi = true;
        Spd05Btn.IsChecked = Math.Abs(_exportSpeed - 0.5) < 0.001;
        Spd10Btn.IsChecked = Math.Abs(_exportSpeed - 1.0) < 0.001;
        Spd15Btn.IsChecked = Math.Abs(_exportSpeed - 1.5) < 0.001;
        Spd20Btn.IsChecked = Math.Abs(_exportSpeed - 2.0) < 0.001;
        CustomSpeedBox.Text = _exportSpeed.ToString("0.##", CultureInfo.InvariantCulture);
        _updatingUi = false;

        if (_videoInfo != null) VideoPlayer.SpeedRatio = _isTrimMode ? _exportSpeed : 1.0;
        UpdateExportEstimate();
    }

    private void SetMaxSize(double mb)
    {
        _maxSizeMb = Math.Max(0, mb);
        _updatingUi = true;
        SizeUnlimBtn.IsChecked = _maxSizeMb <= 0;
        Size20Btn.IsChecked = Math.Abs(_maxSizeMb - 20) < 0.001;
        Size50Btn.IsChecked = Math.Abs(_maxSizeMb - 50) < 0.001;
        Size95Btn.IsChecked = Math.Abs(_maxSizeMb - 95) < 0.001;
        CustomSizeBox.Text = _maxSizeMb > 0 ? _maxSizeMb.ToString("0.##", CultureInfo.InvariantCulture) : "";
        _updatingUi = false;

        UpdateExportEstimate();
    }

    private void SpeedPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ToggleButton tb &&
            double.TryParse(tb.Tag?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var spd))
            SetSpeed(spd);
    }

    private void CustomSpeedBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (double.TryParse(CustomSpeedBox.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var spd) && spd >= 0.1 && spd <= 16.0)
        {
            _exportSpeed = spd;
            _updatingUi = true;
            Spd05Btn.IsChecked = Math.Abs(spd - 0.5) < 0.001;
            Spd10Btn.IsChecked = Math.Abs(spd - 1.0) < 0.001;
            Spd15Btn.IsChecked = Math.Abs(spd - 1.5) < 0.001;
            Spd20Btn.IsChecked = Math.Abs(spd - 2.0) < 0.001;
            _updatingUi = false;
            if (_videoInfo != null) VideoPlayer.SpeedRatio = _exportSpeed;
            UpdateExportEstimate();
        }
    }

    private void SizePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ToggleButton tb &&
            double.TryParse(tb.Tag?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var mb))
            SetMaxSize(mb);
    }

    private void CustomSizeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingUi) return;
        var txt = CustomSizeBox.Text.Trim();
        if (string.IsNullOrEmpty(txt)) { SetMaxSize(0); return; }
        if (double.TryParse(txt, NumberStyles.Any, CultureInfo.InvariantCulture, out var mb) && mb > 0 && mb <= 10000)
        {
            _maxSizeMb = mb;
            _updatingUi = true;
            SizeUnlimBtn.IsChecked = false;
            Size20Btn.IsChecked = Math.Abs(mb - 20) < 0.001;
            Size50Btn.IsChecked = Math.Abs(mb - 50) < 0.001;
            Size95Btn.IsChecked = Math.Abs(mb - 95) < 0.001;
            _updatingUi = false;
            UpdateExportEstimate();
        }
    }

    private void UpdateHudAndCounters()
    {
        if (_videoInfo == null) return;

        double curSec = _videoInfo.FrameToTime(_currentFrame);
        CurrentTimeText.Text = FormatTimeMs(curSec);
        TotalTimeText.Text = FormatTimeMs(_videoInfo.DurationSeconds);
        FrameCounterText.Text = $"  ·  F{_currentFrame} / {Math.Max(0, _videoInfo.TotalFrames - 1)} ({_videoInfo.Fps:F0}fps)";
        VideoInfoHudText.Text = $"{_videoInfo.Width}×{_videoInfo.Height} · {_videoInfo.Fps:F1} fps · {_videoInfo.FileSizeMb:F2} MB";

        int selFrames = Math.Max(1, _trimEndFrame - _trimStartFrame + 1);
        double selDur = Math.Max(0.01, selFrames / _videoInfo.Fps);
        TrimBarSummaryText.Text = $"選取 {FormatTimeMs(_videoInfo.FrameToTime(_trimStartFrame))} – {FormatTimeMs(_videoInfo.FrameToTime(_trimEndFrame))}（{selDur:F2} 秒 / {selFrames} 幀）";
    }

    private void UpdateExportEstimate()
    {
        if (_videoInfo == null) return;
        int selFrames = Math.Max(1, _trimEndFrame - _trimStartFrame + 1);
        double selDur = Math.Max(0.02, selFrames / _videoInfo.Fps);

        var (outDur, vKbps, aKbps) = VideoExportService.EstimateOutput(selDur, _exportSpeed, _maxSizeMb, _videoInfo.HasAudio);
        if (_maxSizeMb <= 0)
        {
            ExportEstimateText.Text = $"預估輸出：{outDur:F2} 秒 · {_exportSpeed:0.##}x · {_videoInfo.Fps:F0} fps 高品質輸出";
        }
        else
        {
            string brText = vKbps >= 1000 ? $"{vKbps / 1000.0:F2} Mbps" : $"{vKbps} kbps";
            ExportEstimateText.Text = $"預估輸出：{outDur:F2} 秒 · 2-Pass 嚴格上限 ≤ {_maxSizeMb:0.##} MB（視訊 ~{brText} + 音訊 {aKbps}k）";
        }
    }

    private static string FormatTimeMs(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.Hours > 0
            ? $"{ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}";
    }

    // ==================== APPLY / EXPORT / SAVE / COPY ====================

    private async void ApplyExportBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_videoInfo == null || string.IsNullOrEmpty(_originalVideoPath)) return;
        var outPath = Path.Combine(SettingsService.TempRecordingsDir, $"Trimmed_{DateTime.Now:yyyyMMdd-HHmmss}.mp4");
        var res = await RunExportFlowAsync(outPath);
        if (res.Success)
        {
            // Persist applied trim parameters against the ORIGINAL source so subsequent Trim reopens original!
            _lastAppliedStartFrame = _trimStartFrame;
            _lastAppliedEndFrame = _trimEndFrame;
            _lastAppliedSpeed = _exportSpeed;
            _lastAppliedMaxSizeMb = _maxSizeMb;
            _activePlaybackPath = res.OutputPath;
            _hasUnsavedVideoEdits = true;

            SetTrimMode(false);
            await LoadVideoIntoPlayerAsync(res.OutputPath, preProbed: null, initialFrame: 0, loadFilmstrip: false);
            if (SettingsService.Current.AutoCopyRecordingToClipboard) CopyFileToClipboard(res.OutputPath);
            ShowToast(res.Message);
        }
    }

    private async void ExportSaveAsBtn_Click(object sender, RoutedEventArgs e)
    {
        await ExportSaveAsInteractiveAsync();
    }

    private async Task<bool> ExportSaveAsInteractiveAsync()
    {
        if (_videoInfo == null) return false;
        var dlg = new SaveFileDialog
        {
            Title = "匯出影片為",
            Filter = "MP4 影片 (*.mp4)|*.mp4",
            FileName = $"螢幕錄製_{DateTime.Now:yyyyMMdd_HHmmss}.mp4",
            InitialDirectory = Directory.Exists(SettingsService.Current.LastSaveAsFolder)
                ? SettingsService.Current.LastSaveAsFolder
                : SettingsService.Current.AutoSaveFolder
        };
        if (dlg.ShowDialog(this) != true) return false;

        SettingsService.Current.LastSaveAsFolder = Path.GetDirectoryName(dlg.FileName) ?? SettingsService.Current.LastSaveAsFolder;
        SettingsService.Save();

        var res = await RunExportFlowAsync(dlg.FileName);
        if (res.Success)
        {
            _lastAppliedStartFrame = _trimStartFrame;
            _lastAppliedEndFrame = _trimEndFrame;
            _lastAppliedSpeed = _exportSpeed;
            _lastAppliedMaxSizeMb = _maxSizeMb;
            _hasUnsavedVideoEdits = false;
            ShowToast($"{res.Message} → {Path.GetFileName(dlg.FileName)}");
            return true;
        }
        return false;
    }

    private async Task<ExportResult> RunExportFlowAsync(string outputPath)
    {
        var srcInfo = _originalVideoInfo ?? _videoInfo;
        if (srcInfo == null) return new ExportResult(false, "", 0, "尚未載入影片");
        StopPlaybackInternal();

        double startSec = srcInfo.FrameToTime(_trimStartFrame);
        double endSec = Math.Min(srcInfo.DurationSeconds, (_trimEndFrame + 1) / srcInfo.Fps);
        if (endSec <= startSec) endSec = Math.Min(srcInfo.DurationSeconds, startSec + srcInfo.FrameDurationMs / 1000.0);

        var opt = new ExportOptions
        {
            InputPath = _originalVideoPath, // Always render from original untrimmed source (non-destructive)
            OutputPath = outputPath,
            StartSeconds = startSec,
            EndSeconds = endSec,
            TargetFps = srcInfo.Fps,
            Speed = _exportSpeed,
            MaxSizeMb = _maxSizeMb,
            HasAudio = srcInfo.HasAudio,
            PreferNvenc = SettingsService.Current.PreferHardwareEncoding
        };

        _exportCts = new CancellationTokenSource();
        ExportOverlay.Visibility = Visibility.Visible;
        ExportProgressBar.Value = 0;
        ExportStatusText.Text = "正在處理影片...";
        ExportDetailText.Text = $"{FormatTimeMs(startSec)} – {FormatTimeMs(endSec)} · {_exportSpeed:0.##}x" +
                                (_maxSizeMb > 0 ? $" · 上限 {_maxSizeMb:0.##} MB" : "");

        var prog = new Progress<(double pct, string status)>(p =>
        {
            ExportProgressBar.Value = p.pct;
            ExportStatusText.Text = p.status;
        });

        ExportResult res;
        try
        {
            res = await VideoExportService.ExportAsync(opt, prog, _exportCts.Token);
        }
        catch (OperationCanceledException)
        {
            res = new ExportResult(false, outputPath, 0, "已取消匯出");
        }
        finally
        {
            ExportOverlay.Visibility = Visibility.Collapsed;
            _exportCts?.Dispose();
            _exportCts = null;
        }

        if (!res.Success && res.Message != "已取消匯出")
            MessageBox.Show(res.Message, "匯出失敗", MessageBoxButton.OK, MessageBoxImage.Warning);

        return res;
    }

    private void CancelExportBtn_Click(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    // ==================== COMMAND BAR & VOLUME FLYOUT ====================

    private void MainCameraBtn_Click(object sender, RoutedEventArgs e)
    {
        SettingsService.Current.IsRecordingMode = false;
        SettingsService.Save();
        SyncSettingsUi();
    }

    private void MainVideoBtn_Click(object sender, RoutedEventArgs e)
    {
        SettingsService.Current.IsRecordingMode = true;
        SettingsService.Save();
        SyncSettingsUi();
    }

    private void InkToolBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ToggleButton tb && tb.Tag is string tool)
            ApplyInkTool(tool);
    }

    private void ApplyInkTool(string tool)
    {
        PenToolBtn.IsChecked = tool == "Pen";
        HighlighterToolBtn.IsChecked = tool == "Highlighter";
        EraserToolBtn.IsChecked = tool == "Eraser";

        if (tool == "Eraser")
        {
            ScreenshotInkCanvas.EditingMode = InkCanvasEditingMode.EraseByStroke;
        }
        else
        {
            bool isHi = tool == "Highlighter";
            var activeColor = isHi ? _hiColor : _penColor;
            ScreenshotInkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            var da = new DrawingAttributes
            {
                Color = activeColor,
                FitToCurve = true,
                IsHighlighter = isHi,
                Width = isHi ? 16 : 3.5,
                Height = isHi ? 16 : 3.5,
                StylusTip = isHi ? StylusTip.Rectangle : StylusTip.Ellipse
            };
            ScreenshotInkCanvas.DefaultDrawingAttributes = da;
            UpdateMainSwatchHighlight(activeColor);
        }
    }

    private void UpdateMainSwatchHighlight(Color activeColor)
    {
        var accentBrush = (Brush)FindResource("AccentBrush");
        foreach (var child in MainInkSwatchPanel.Children)
        {
            if (child is Button btn && btn.Tag is string hex)
            {
                var c = (Color)ColorConverter.ConvertFromString(hex);
                bool selected = c == activeColor;
                btn.BorderBrush = selected ? accentBrush : Brushes.Transparent;
                btn.Background = selected ? new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)) : Brushes.Transparent;
            }
        }
    }

    private void InkColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string hex)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            bool isHi = HighlighterToolBtn.IsChecked == true;
            if (isHi)
            {
                _hiColor = c;
                MainHiColorDot.Background = new SolidColorBrush(c);
                ApplyInkTool("Highlighter");
            }
            else
            {
                _penColor = c;
                MainPenColorDot.Background = new SolidColorBrush(c);
                ApplyInkTool("Pen");
            }
        }
    }

    private void UpdateInkUndoRedoButtons()
    {
        UndoInkBtn.IsEnabled = _inkUndoStack.Count > 0;
        RedoInkBtn.IsEnabled = _inkRedoStack.Count > 0;
    }

    private void UpdateUnsavedScreenshotState()
    {
        var currentTop = _inkUndoStack.Count > 0 ? _inkUndoStack.Peek() : null;
        bool matchesSaved = ReferenceEquals(currentTop, _savedInkAnchor)
                            || (_savedInkAnchor == null && ScreenshotInkCanvas.Strokes.Count == 0);
        _hasUnsavedScreenshotEdits = !matchesSaved;
    }

    private void UndoInkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_inkUndoStack.Count == 0) return;
        var step = _inkUndoStack.Pop();
        _isReplayingInkHistory = true;
        try
        {
            foreach (var s in step.Added) ScreenshotInkCanvas.Strokes.Remove(s);
            foreach (var s in step.Removed)
            {
                if (!ScreenshotInkCanvas.Strokes.Contains(s))
                    ScreenshotInkCanvas.Strokes.Add(s);
            }
        }
        finally
        {
            _isReplayingInkHistory = false;
        }
        _inkRedoStack.Push(step);
        UpdateInkUndoRedoButtons();
        UpdateUnsavedScreenshotState();
    }

    private void RedoInkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_inkRedoStack.Count == 0) return;
        var step = _inkRedoStack.Pop();
        _isReplayingInkHistory = true;
        try
        {
            foreach (var s in step.Removed) ScreenshotInkCanvas.Strokes.Remove(s);
            foreach (var s in step.Added)
            {
                if (!ScreenshotInkCanvas.Strokes.Contains(s))
                    ScreenshotInkCanvas.Strokes.Add(s);
            }
        }
        finally
        {
            _isReplayingInkHistory = false;
        }
        _inkUndoStack.Push(step);
        UpdateInkUndoRedoButtons();
        UpdateUnsavedScreenshotState();
    }

    private void ClearInkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ScreenshotInkCanvas.Strokes.Count == 0) return;
        ScreenshotInkCanvas.Strokes.Clear();
    }

    private async void NewRecordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedChangesAsync()) return;
        StopPlaybackInternal();
        ((App)Application.Current).StartNewCaptureFlow();
    }

    private void SnippingModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (SnippingModeComboBox.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out int mode))
        {
            SettingsService.Current.CaptureMode = mode;
            SettingsService.Save();
        }
    }

    private void SnipDelayComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (SnipDelayComboBox.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out int delay))
        {
            SettingsService.Current.CountdownSeconds = delay;
            SettingsService.Save();
        }
    }

    private void FpsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (FpsComboBox.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out int fps))
        {
            SettingsService.Current.TargetFps = fps;
            SettingsService.Save();
            SyncSettingsUi();
        }
    }

    private void MoreMenuButton_Click(object sender, RoutedEventArgs e)
    {
        MoreContextMenu.PlacementTarget = MoreMenuButton;
        MoreContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        MoreContextMenu.IsOpen = true;
    }

    private async void OpenFileBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedChangesAsync()) return;
        var dlg = new OpenFileDialog
        {
            Title = "開啟影片或圖片檔案",
            Filter = "影片與圖片 (*.mp4;*.mkv;*.mov;*.webm;*.png;*.jpg;*.jpeg;*.bmp)|*.mp4;*.mkv;*.mov;*.webm;*.png;*.jpg;*.jpeg;*.bmp|所有檔案 (*.*)|*.*",
            InitialDirectory = Directory.Exists(SettingsService.Current.LastOpenFolder)
                ? SettingsService.Current.LastOpenFolder
                : SettingsService.Current.AutoSaveFolder
        };
        if (dlg.ShowDialog(this) == true)
        {
            SettingsService.Current.LastOpenFolder = Path.GetDirectoryName(dlg.FileName) ?? SettingsService.Current.LastOpenFolder;
            SettingsService.Save();
            await OpenMediaPathAsync(dlg.FileName);
        }
    }

    private async Task OpenMediaPathAsync(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp")
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                LoadCapturedScreenshot(bmp, isFreshCapture: false, existingPath: path);
            }
            else if (ext is ".mp4" or ".mkv" or ".mov" or ".webm" or ".avi")
            {
                await LoadRecordedVideoAsync(path, isFreshRecording: false);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"無法開啟檔案：{ex.Message}", "剪取工具 Plus", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveAsBtn_Click(object sender, RoutedEventArgs e) => SaveCurrentMediaInteractive();

    private bool SaveCurrentMediaInteractive()
    {
        if (_isShowingScreenshot && _currentScreenshot != null)
        {
            var imgDlg = new SaveFileDialog
            {
                Title = "另存截圖",
                Filter = "PNG 圖片 (*.png)|*.png",
                FileName = $"螢幕擷取畫面_{DateTime.Now:yyyyMMdd_HHmmss}.png",
                InitialDirectory = Directory.Exists(SettingsService.Current.LastSaveAsFolder)
                    ? SettingsService.Current.LastSaveAsFolder
                    : SettingsService.Current.AutoSaveScreenshotsFolder
            };
            if (imgDlg.ShowDialog(this) == true)
            {
                var finalBmp = RenderAnnotatedScreenshot();
                ScreenshotService.SavePng(finalBmp, imgDlg.FileName);
                _currentScreenshotPath = imgDlg.FileName;
                _savedInkAnchor = _inkUndoStack.Count > 0 ? _inkUndoStack.Peek() : null;
                _hasUnsavedScreenshotEdits = false;
                MenuShowCurrentFile.IsEnabled = true;
                SettingsService.Current.LastSaveAsFolder = Path.GetDirectoryName(imgDlg.FileName) ?? SettingsService.Current.LastSaveAsFolder;
                SettingsService.Save();
                ShowToast($"已儲存：{Path.GetFileName(imgDlg.FileName)}");
                return true;
            }
            return false;
        }

        if (string.IsNullOrEmpty(_currentVideoPath) || !File.Exists(_currentVideoPath)) return false;
        var dlg = new SaveFileDialog
        {
            Title = "另存新檔",
            Filter = "MP4 影片 (*.mp4)|*.mp4",
            FileName = Path.GetFileName(_currentVideoPath),
            InitialDirectory = Directory.Exists(SettingsService.Current.LastSaveAsFolder)
                ? SettingsService.Current.LastSaveAsFolder
                : SettingsService.Current.AutoSaveFolder
        };
        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                bool sameFile = string.Equals(
                    Path.GetFullPath(_currentVideoPath),
                    Path.GetFullPath(dlg.FileName),
                    StringComparison.OrdinalIgnoreCase);
                if (!sameFile)
                {
                    File.Copy(_currentVideoPath, dlg.FileName, overwrite: true);
                }
                _hasUnsavedVideoEdits = false;
                SettingsService.Current.LastSaveAsFolder = Path.GetDirectoryName(dlg.FileName) ?? SettingsService.Current.LastSaveAsFolder;
                SettingsService.Save();
                ShowToast($"已儲存：{Path.GetFileName(dlg.FileName)}");
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"儲存失敗：{ex.Message}", "剪取工具 Plus", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }
        return false;
    }

    private void CopyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isShowingScreenshot && _currentScreenshot != null)
        {
            ScreenshotService.CopyImageToClipboard(RenderAnnotatedScreenshot());
            ShowToast("已複製圖片至剪貼簿");
            return;
        }
        if (string.IsNullOrEmpty(_currentVideoPath) || !File.Exists(_currentVideoPath)) return;
        CopyFileToClipboard(_currentVideoPath);
        ShowToast("已複製影片至剪貼簿");
    }

    private void OpenFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var p = _isShowingScreenshot ? _currentScreenshotPath : _currentVideoPath;
        if (string.IsNullOrEmpty(p) || !File.Exists(p)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{p}\"") { UseShellExecute = true });
    }

    private void OpenScreenshotsFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = SettingsService.Current.AutoSaveScreenshotsFolder;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void OpenRecordingsFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = SettingsService.Current.AutoSaveFolder;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void VolumeButton_Click(object sender, RoutedEventArgs e) => VolumeFlyout.IsOpen = !VolumeFlyout.IsOpen;

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        VideoPlayer.IsMuted = _isMuted;
        UpdateVolumeGlyphs();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VideoPlayer != null) VideoPlayer.Volume = e.NewValue;
        UpdateVolumeGlyphs();
    }

    private void UpdateVolumeGlyphs()
    {
        if (VolumeIcon == null || FlyoutMuteIcon == null) return;
        string g = (_isMuted || VolumeSlider.Value <= 0.001) ? "\uE74F" : "\uE767";
        VolumeIcon.Text = g;
        FlyoutMuteIcon.Text = g;
    }

    private static void CopyFileToClipboard(string path)
    {
        try { Clipboard.SetFileDropList(new StringCollection { path }); } catch { }
    }

    private void ShowToast(string text)
    {
        ToastBannerText.Text = text;
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ==================== FULL-PAGE SETTINGS VIEW ====================

    private void OpenSettingsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        StopPlaybackInternal();
        SyncSettingsUi();
        MainContentPage.Visibility = Visibility.Collapsed;
        SettingsFullPage.Visibility = Visibility.Visible;
    }

    private void CloseSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        SettingsFullPage.Visibility = Visibility.Collapsed;
        MainContentPage.Visibility = Visibility.Visible;
        SyncSettingsUi();
    }

    private void SetFpsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (SetFpsComboBox.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out int fps))
        {
            SettingsService.Current.TargetFps = fps;
            SettingsService.Save();
            SyncSettingsUi();
        }
    }

    private void SettingsChanged_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        var s = SettingsService.Current;
        s.AutoSaveScreenshots = SetAutoSaveShotChk.IsChecked == true;
        s.AutoCopyScreenshots = SetAutoCopyShotChk.IsChecked == true;
        s.ConfirmUnsavedScreenshotChanges = SetAskSaveShotChk.IsChecked == true;
        s.AutoSaveRecordings = SetAutoSaveChk.IsChecked == true;
        s.AutoCopyRecordingToClipboard = SetAutoCopyChk.IsChecked == true;
        s.ConfirmUnsavedRecordingChanges = SetAskSaveRecChk.IsChecked == true;
        s.IncludeSystemAudioByDefault = SetSysAudioChk.IsChecked == true;
        s.IncludeMicrophoneByDefault = SetMicChk.IsChecked == true;
        s.IncludeCursorInRecording = SetCursorChk.IsChecked == true;
        s.PreferHardwareEncoding = SetHwEncChk.IsChecked == true;
        s.StartWithWindows = SetStartWithWindowsChk.IsChecked == true;
        SettingsService.SetAutoStart(s.StartWithWindows);
        SettingsService.Save();
        SyncSettingsUi();
    }

    private void BrowseAutoSaveShotBtn_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "選擇螢幕擷取畫面自動儲存資料夾",
            SelectedPath = SettingsService.Current.AutoSaveScreenshotsFolder
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SettingsService.Current.AutoSaveScreenshotsFolder = dlg.SelectedPath;
            SettingsService.Save();
            SyncSettingsUi();
        }
    }

    private void BrowseAutoSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "選擇螢幕錄製自動儲存資料夾",
            SelectedPath = SettingsService.Current.AutoSaveFolder
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SettingsService.Current.AutoSaveFolder = dlg.SelectedPath;
            SettingsService.Save();
            SyncSettingsUi();
        }
    }

    private void SetHotkeyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (SetHotkeyComboBox.SelectedItem is not ComboBoxItem ci) return;
        var s = SettingsService.Current;
        switch (ci.Tag?.ToString())
        {
            case "CtrlShiftR":
                s.HotkeyModifiers = 0x0002 | 0x0004;
                s.HotkeyVirtualKey = 0x52;
                s.HotkeyDisplay = "Ctrl + Shift + R";
                break;
            case "WinAltS":
                s.HotkeyModifiers = 0x0001 | 0x0008;
                s.HotkeyVirtualKey = 0x53;
                s.HotkeyDisplay = "Win + Alt + S";
                break;
            default:
                s.HotkeyModifiers = 0x0001 | 0x0004;
                s.HotkeyVirtualKey = 0x53;
                s.HotkeyDisplay = "Alt + Shift + S";
                break;
        }
        SettingsService.Save();
        bool ok = ((App)Application.Current).SetupGlobalHotkey();
        ((App)Application.Current).UpdateTrayTooltip();
        SyncSettingsUi();
        if (!ok)
        {
            MessageBox.Show($"無法註冊快捷鍵 {s.HotkeyDisplay}（可能已被其他程式佔用），請改選其他組合。", "快捷鍵衝突", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ReimportSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        var (_, summary) = SettingsService.TryMigrateFromSnippingTool(SettingsService.Current);
        SettingsService.Save();
        SyncSettingsUi();
        MessageBox.Show($"已完成偏好設定同步：\n\n{summary}", "偏好設定移植", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void ExitAppMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedChangesAsync()) return;
        ((App)Application.Current).ExitApplication();
    }

    // ==================== DRAG & DROP + KEYBOARD SHORTCUTS ====================

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            if (!await ConfirmUnsavedChangesAsync()) return;
            await OpenMediaPathAsync(files[0]);
        }
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (UnsavedDialogOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _unsavedDialogTcs?.TrySetResult("Cancel");
            }
            return;
        }

        if (Keyboard.FocusedElement is TextBox) return;

        // Back from full-page Settings (Esc or Alt+Left, matching native BackAccelerator / LeftAccelerator!)
        if (SettingsFullPage.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape || (e.Key == Key.Left && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)))
            {
                e.Handled = true;
                CloseSettingsBtn_Click(this, new RoutedEventArgs());
            }
            return;
        }

        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        if (ctrl && e.Key == Key.N) { e.Handled = true; NewRecordBtn_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.O) { e.Handled = true; OpenFileBtn_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.S) { e.Handled = true; SaveAsBtn_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.C) { e.Handled = true; CopyBtn_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.Z && _isShowingScreenshot) { e.Handled = true; UndoInkBtn_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.Y && _isShowingScreenshot) { e.Handled = true; RedoInkBtn_Click(this, new RoutedEventArgs()); return; }

        if (_isTrimMode && e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelTrimBtn_Click(this, new RoutedEventArgs());
            return;
        }

        if (_videoInfo == null) return;

        switch (e.Key)
        {
            case Key.Space:
                e.Handled = true;
                PlayPauseBtn_Click(this, new RoutedEventArgs());
                break;
            case Key.OemComma:
            case Key.Left:
                e.Handled = true;
                await StepFramesAsync(shift ? -10 : -1);
                break;
            case Key.OemPeriod:
            case Key.Right:
                e.Handled = true;
                await StepFramesAsync(shift ? +10 : +1);
                break;
            case Key.OemOpenBrackets:
                if (_isTrimMode) { e.Handled = true; SetInAtPlayhead_Click(this, new RoutedEventArgs()); }
                break;
            case Key.OemCloseBrackets:
                if (_isTrimMode) { e.Handled = true; SetOutAtPlayhead_Click(this, new RoutedEventArgs()); }
                break;
            case Key.T:
                e.Handled = true;
                if (_isTrimMode)
                {
                    if (!await ConfirmUnsavedChangesAsync(onlyCheckPendingTrim: true)) return;
                    await ExitTrimModeToActivePlaybackAsync();
                }
                else await EnterTrimModeAsync();
                break;
            case Key.M:
                e.Handled = true;
                MuteBtn_Click(this, new RoutedEventArgs());
                break;
        }
    }

    private async void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        if (!await ConfirmUnsavedChangesAsync()) return;
        StopPlaybackInternal();
        Hide();
    }

    public void DisposeResources()
    {
        StopPlaybackInternal();
        try { _frameLoadCts?.Cancel(); _frameLoadCts?.Dispose(); } catch { }
        try { _filmstripCts?.Cancel(); _filmstripCts?.Dispose(); } catch { }
        try { _exportCts?.Cancel(); _exportCts?.Dispose(); } catch { }
        _frameCache.Dispose();
    }
}
