using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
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
    private bool _isEditingExtractedFrame;
    private int _extractedFrameIndex = -1;
    private CancellationTokenSource? _captureFrameCts;
    private bool _needsRehydrateOnShow;
    private long _videoLoadGeneration;
    private CancellationTokenSource? _idleTrimCts;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);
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

    private const double MaxNativeMediaElementSpeedRatio = 8.0;
    private double _exportSpeed = 1.0;
    private bool _isHighSpeedPlayback;
    private readonly System.Diagnostics.Stopwatch _highSpeedStopwatch = new();
    private double _highSpeedAnchorSec;
    private bool _highSpeedDecodingFrame;
    private CancellationTokenSource? _highSpeedFrameCts;
    private double _maxSizeMb = 0.0;

    private TimelineDragMode _dragMode = TimelineDragMode.None;
    private CancellationTokenSource? _frameLoadCts;
    private CancellationTokenSource? _filmstripCts;
    private CancellationTokenSource? _exportCts;
    private CancellationTokenSource? _proxyCts;
    private CancellationTokenSource? _ocrCts;
    private OcrRecognitionResult? _lastOcrResult;

    private string _playbackProxyPath = "";
    private string _playbackProxySourcePath = "";
    private bool _isBuildingProxy;

    private const double MinVideoPreviewZoom = 1.0;
    private const double MaxVideoPreviewZoom = 5.0;
    private static readonly double[] VideoPreviewZoomSteps = [1.0, 1.25, 1.5, 2.0, 2.5, 3.0, 4.0, 5.0];
    private double _videoPreviewZoom = 1.0;
    private bool _isPanningVideo;
    private Point _videoPanStartPoint;
    private double _videoPanStartHOffset;
    private double _videoPanStartVOffset;
    private CancellationTokenSource? _nativeFrameCts;

    private double _timelineZoom = 1.0;
    private double _timelineViewStart = 0.0;
    private bool _isPanningTimeline;
    private double _panLastX;
    private bool _isDraggingZoomThumb;
    private double _zoomThumbDragOffset;
    private bool _isPreviewingHandle;
    private bool _isExportingFrame;
    private int _lastDisplayedFrame;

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

    public void SyncSettingsUi()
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
        SelectComboByTag(SnippingModeComboBox, s.GetActiveCaptureMode(s.IsRecordingMode).ToString());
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
        CancelIdleMemoryTrim();
        _needsRehydrateOnShow = false;
        SettingsFullPage.Visibility = Visibility.Collapsed;
        MainContentPage.Visibility = Visibility.Visible;

        CloseVideoPlayerInternal();
        CleanupProxyFile();
        _frameCache.Clear();
        FramePreviewImage.Source = null;
        FilmstripGrid.Children.Clear();
        _videoLoadGeneration++;
        _isTrimMode = false;
        _currentVideoPath = "";
        _originalVideoPath = "";
        _activePlaybackPath = "";
        _videoInfo = null;
        _originalVideoInfo = null;
        ResetVideoPreviewZoom();

        CancelCaptureFrame();
        ExitOcrMode();
        _isEditingExtractedFrame = false;
        _extractedFrameIndex = -1;
        ExtractedFrameLeftPanel.Visibility = Visibility.Collapsed;
        PlaybackLeftToolsPanel.Visibility = Visibility.Visible;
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
        ExportFrameButton.Visibility = Visibility.Collapsed;
        UpdateExportFrameButtonsState();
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

        CancelIdleMemoryTrim();
        _needsRehydrateOnShow = false;

        // Close Settings & Screenshot view if open and release screenshot memory
        CancelCaptureFrame();
        SettingsFullPage.Visibility = Visibility.Collapsed;
        MainContentPage.Visibility = Visibility.Visible;
        ExitOcrMode();
        _isEditingExtractedFrame = false;
        _extractedFrameIndex = -1;
        ExtractedFrameLeftPanel.Visibility = Visibility.Collapsed;
        PlaybackLeftToolsPanel.Visibility = Visibility.Visible;
        _isShowingScreenshot = false;
        _currentScreenshot = null;
        _currentScreenshotPath = "";
        ScreenshotImage.Source = null;
        _updatingUi = true;
        ScreenshotInkCanvas.Strokes.Clear();
        _inkUndoStack.Clear();
        _inkRedoStack.Clear();
        _savedInkAnchor = null;
        UpdateInkUndoRedoButtons();
        _updatingUi = false;
        ScreenshotStageGrid.Visibility = Visibility.Collapsed;
        AnnotationToolbar.Visibility = Visibility.Collapsed;

        CloseVideoPlayerInternal();
        CleanupProxyFile();

        string activePath = path;
        if (isFreshRecording && SettingsService.Current.AutoSaveRecordings)
        {
            try
            {
                var dir = SettingsService.Current.AutoSaveFolder;
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, $"螢幕錄製 {DateTime.Now:yyyy-MM-dd HHmmss}.mp4");
                await Task.Run(() => File.Copy(path, dest, overwrite: true));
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
        ResetTimelineZoom();

        // Ensure VideoStageGrid is visible BEFORE assigning VideoPlayer.Source so WPF MediaElement mounts and opens reliably!
        InitialViewPanel.Visibility = Visibility.Collapsed;
        VideoStageGrid.Visibility = Visibility.Visible;
        TrimBtnDivider.Visibility = Visibility.Visible;
        TrimButton.Visibility = Visibility.Visible;
        ExportFrameButton.Visibility = Visibility.Visible;
        SaveButton.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Visible;
        MenuShowCurrentFile.IsEnabled = true;

        await LoadVideoIntoPlayerAsync(activePath, _originalVideoInfo);

        SetTrimMode(false);
        SetSpeed(1.0);
        SetMaxSize(0);
        ResetVideoPreviewZoom();
        SyncSettingsUi();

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

    private void CloseVideoPlayerInternal()
    {
        CancelNativeFrameUpgrade();
        StopPlaybackInternal();
        try { VideoPlayer.Stop(); } catch { }
        try { VideoPlayer.Close(); } catch { }
        VideoPlayer.Source = null;
    }

    private void CleanupProxyFile()
    {
        try { _proxyCts?.Cancel(); _proxyCts?.Dispose(); } catch { }
        _proxyCts = null;
        _isBuildingProxy = false;
        if (!string.IsNullOrEmpty(_playbackProxyPath))
        {
            var oldProxy = _playbackProxyPath;
            _playbackProxyPath = "";
            _playbackProxySourcePath = "";
            try { if (File.Exists(oldProxy)) File.Delete(oldProxy); } catch { }
        }
    }

    private string GetActiveMediaElementPath(string sourcePath)
    {
        if (!string.IsNullOrEmpty(_playbackProxyPath) &&
            string.Equals(_playbackProxySourcePath, sourcePath, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(_playbackProxyPath))
        {
            return _playbackProxyPath;
        }
        return sourcePath;
    }

    private void AssignVideoPlayerSource(string mediaPath)
    {
        var fullPath = Path.GetFullPath(mediaPath);
        VideoPlayer.Source = new Uri(fullPath, UriKind.Absolute);
        VideoPlayer.Volume = VolumeSlider.Value;
        VideoPlayer.IsMuted = true; // Temporarily muted during silent prime to prevent any audio blip
        VideoPlayer.SpeedRatio = GetNativeSpeedRatio();
        // Prime MediaElement immediately so MediaOpened / MediaFailed fires right away instead of deferring until Play()
        try
        {
            VideoPlayer.Play();
            VideoPlayer.Pause();
        }
        catch { }
        VideoPlayer.IsMuted = _isMuted;
    }

    private async Task LoadVideoIntoPlayerAsync(string path, VideoInfo? preProbed = null, int initialFrame = 0, bool loadFilmstrip = false)
    {
        CancelCaptureFrame();
        long myGen = ++_videoLoadGeneration;
        CloseVideoPlayerInternal();

        var probedInfo = preProbed ?? await FrameCacheService.ProbeAsync(path);
        if (_videoLoadGeneration != myGen) return;

        _currentVideoPath = path;
        _videoInfo = probedInfo;
        _frameCache.LoadVideo(_videoInfo);

        if (!_isTrimMode)
        {
            _trimStartFrame = 0;
            _trimEndFrame = Math.Max(0, _videoInfo.TotalFrames - 1);
        }
        _currentFrame = TimelineViewportMath.ClampPlayheadFrame(
            initialFrame, _isTrimMode, _trimStartFrame, _trimEndFrame, _videoInfo.TotalFrames);

        AssignVideoPlayerSource(GetActiveMediaElementPath(path));

        _lastDisplayedFrame = _currentFrame;
        UpdateExportFrameButtonsState();
        UpdateHudAndCounters();
        UpdateTimelineVisuals();
        UpdateExportEstimate();

        await ShowExactFrameAsync(_currentFrame);
        if (_videoLoadGeneration != myGen) return;

        if (loadFilmstrip)
        {
            _ = LoadFilmstripAsync();
        }
    }

    private async Task LoadFilmstripAsync()
    {
        var oldCts = _filmstripCts;
        _filmstripCts = new CancellationTokenSource();
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }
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
        CancelNativeFrameUpgrade();
        _currentFrame = Math.Clamp(frameIndex, 0, Math.Max(0, _videoInfo.TotalFrames - 1));
        _lastDisplayedFrame = _currentFrame;
        UpdateHudAndCounters();
        UpdateTimelineVisuals();

        var oldCts = _frameLoadCts;
        _frameLoadCts = new CancellationTokenSource();
        var ct = _frameLoadCts.Token;
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }

        if (_videoPreviewZoom > 1.001 && _dragMode == TimelineDragMode.None &&
            _frameCache.TryGetNativeCachedFrame(_currentFrame, out var nativeCached) && nativeCached != null)
        {
            FramePreviewImage.Source = nativeCached;
            FramePreviewImage.Visibility = Visibility.Visible;
            return;
        }

        if (_frameCache.TryGetCachedFrame(_currentFrame, out var cached) && cached != null)
        {
            FramePreviewImage.Source = cached;
            FramePreviewImage.Visibility = Visibility.Visible;
            if (_videoPreviewZoom > 1.001 && _dragMode == TimelineDragMode.None)
                _ = TryUpgradeToNativeFrameAsync(_currentFrame);
            return;
        }

        try
        {
            // During active rapid mouse dragging, briefly coalesce (18ms) so we only decode the latest cursor position
            bool isDragging = _dragMode != TimelineDragMode.None;
            if (isDragging)
            {
                await Task.Delay(18, ct);
            }

            var bmp = await _frameCache.GetFrameAsync(_currentFrame, ct, singleFrame: isDragging);
            if (!ct.IsCancellationRequested && bmp != null && !_isPlaying)
            {
                FramePreviewImage.Source = bmp;
                FramePreviewImage.Visibility = Visibility.Visible;
                if (_videoPreviewZoom > 1.001 && _dragMode == TimelineDragMode.None)
                    _ = TryUpgradeToNativeFrameAsync(_currentFrame);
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

    private async Task PreviewFrameWithoutMovingPlayheadAsync(int frameIndex)
    {
        if (_videoInfo == null) return;
        CancelNativeFrameUpgrade();
        int target = Math.Clamp(frameIndex, 0, Math.Max(0, _videoInfo.TotalFrames - 1));
        _lastDisplayedFrame = target;

        var oldCts = _frameLoadCts;
        _frameLoadCts = new CancellationTokenSource();
        var ct = _frameLoadCts.Token;
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }

        if (_videoPreviewZoom > 1.001 && _dragMode == TimelineDragMode.None &&
            _frameCache.TryGetNativeCachedFrame(target, out var nativeCached) && nativeCached != null)
        {
            FramePreviewImage.Source = nativeCached;
            FramePreviewImage.Visibility = Visibility.Visible;
            return;
        }

        if (_frameCache.TryGetCachedFrame(target, out var cached) && cached != null)
        {
            FramePreviewImage.Source = cached;
            FramePreviewImage.Visibility = Visibility.Visible;
            if (_videoPreviewZoom > 1.001 && _dragMode == TimelineDragMode.None)
                _ = TryUpgradeToNativeFrameAsync(target);
            return;
        }

        try
        {
            bool isDragging = _dragMode != TimelineDragMode.None;
            if (isDragging)
            {
                await Task.Delay(18, ct);
            }

            var bmp = await _frameCache.GetFrameAsync(target, ct, singleFrame: isDragging);
            if (!ct.IsCancellationRequested && bmp != null && !_isPlaying)
            {
                FramePreviewImage.Source = bmp;
                FramePreviewImage.Visibility = Visibility.Visible;
                if (_videoPreviewZoom > 1.001 && _dragMode == TimelineDragMode.None)
                    _ = TryUpgradeToNativeFrameAsync(target);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void StartPlaybackInternal()
    {
        if (_videoInfo == null) return;
        CancelCaptureFrame();
        CancelNativeFrameUpgrade();
        if (_isBuildingProxy)
        {
            ShowToast("正在建立相容預覽，請稍候片刻再播放...");
            return;
        }

        if (_isTrimMode)
        {
            if (_currentFrame < _trimStartFrame || _currentFrame >= _trimEndFrame)
                _currentFrame = _trimStartFrame;
        }
        else if (_currentFrame >= _videoInfo.TotalFrames - 1)
        {
            _currentFrame = 0;
        }

        if (VideoPlayer.Source == null && !string.IsNullOrEmpty(_currentVideoPath))
        {
            AssignVideoPlayerSource(GetActiveMediaElementPath(_currentVideoPath));
        }

        if (ShouldUseHighSpeedPlayback())
        {
            try { VideoPlayer.Pause(); } catch { }
            _isHighSpeedPlayback = true;
            _highSpeedAnchorSec = _videoInfo.FrameToTime(_currentFrame);
            _highSpeedStopwatch.Restart();
            _highSpeedFrameCts?.Cancel();
            _highSpeedFrameCts?.Dispose();
            _highSpeedFrameCts = new CancellationTokenSource();
            _highSpeedDecodingFrame = false;
            _lastDisplayedFrame = _currentFrame;
            if (_frameCache.TryGetCachedFrame(_currentFrame, out var cached) && cached != null)
            {
                FramePreviewImage.Source = cached;
            }
            FramePreviewImage.Visibility = Visibility.Visible;
        }
        else
        {
            _isHighSpeedPlayback = false;
            VideoPlayer.IsMuted = _isMuted;
            VideoPlayer.Volume = VolumeSlider.Value;
            VideoPlayer.SpeedRatio = GetNativeSpeedRatio();
            VideoPlayer.Position = TimeSpan.FromSeconds(_videoInfo.FrameToTime(_currentFrame));
            FramePreviewImage.Visibility = Visibility.Collapsed;
            VideoPlayer.Play();
        }
        _isPlaying = true;
        PlayPauseIcon.Text = "\uE769";
        UpdateExportFrameButtonsState();
        _playbackTimer.Start();
    }

    private bool ShouldUseHighSpeedPlayback() => _isTrimMode && _exportSpeed > MaxNativeMediaElementSpeedRatio;

    private double GetNativeSpeedRatio() => _isTrimMode
        ? Math.Min(_exportSpeed, MaxNativeMediaElementSpeedRatio)
        : 1.0;

    private void StopPlaybackInternal()
    {
        _isPlaying = false;
        _isHighSpeedPlayback = false;
        _highSpeedStopwatch.Stop();
        try { _highSpeedFrameCts?.Cancel(); _highSpeedFrameCts?.Dispose(); } catch { }
        _highSpeedFrameCts = null;
        _highSpeedDecodingFrame = false;
        _playbackTimer.Stop();
        try { VideoPlayer.Pause(); } catch { }
        _lastDisplayedFrame = _currentFrame;
        PlayPauseIcon.Text = "\uE768";
        UpdateExportFrameButtonsState();
    }

    private void UpdateExportFrameButtonsState()
    {
        bool canExport = !_isShowingScreenshot && _videoInfo != null && !_isPlaying && !_isExportingFrame;
        if (ExportFrameButton != null) ExportFrameButton.IsEnabled = canExport;
        if (TrimExportFrameBtn != null) TrimExportFrameBtn.IsEnabled = canExport;
    }

    private void CancelCaptureFrame()
    {
        var cts = Interlocked.Exchange(ref _captureFrameCts, null);
        if (cts != null)
        {
            // Cancel only; disposal is owned by ExportCurrentFrameBtn_Click's finally block to avoid token registration races.
            try { cts.Cancel(); } catch { }
        }
    }

    private async void ExportCurrentFrameBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isPlaying || _isExportingFrame || _isShowingScreenshot || _videoInfo == null ||
            string.IsNullOrEmpty(_currentVideoPath) || !File.Exists(_currentVideoPath))
            return;

        long loadGen = _videoLoadGeneration;
        bool startedInTrimMode = _isTrimMode;
        string videoPath = _currentVideoPath;
        int frameIndex = Math.Clamp(_lastDisplayedFrame, 0, Math.Max(0, _videoInfo.TotalFrames - 1));

        // Snapshot frame-matched fallback BEFORE awaiting FFmpeg so later scrubbing/switching cannot corrupt it
        BitmapSource? fallbackBmp = null;
        if (_frameCache.TryGetNativeCachedFrame(frameIndex, out var nativeFallback) && nativeFallback != null)
        {
            fallbackBmp = nativeFallback;
        }
        else if (_frameCache.TryGetCachedFrame(frameIndex, out var cachedFallback) && cachedFallback != null)
        {
            fallbackBmp = cachedFallback;
        }
        else if (FramePreviewImage.Visibility == Visibility.Visible &&
                 _lastDisplayedFrame == frameIndex &&
                 FramePreviewImage.Source is BitmapSource visibleBmp)
        {
            fallbackBmp = visibleBmp;
        }

        CancelCaptureFrame();
        var cts = new CancellationTokenSource();
        _captureFrameCts = cts;
        var ct = cts.Token;

        _isExportingFrame = true;
        UpdateExportFrameButtonsState();
        try
        {
            BitmapSource? frameBmp = await _frameCache.GetNativeFrameAsync(frameIndex, ct);
            if (frameBmp == null && !ct.IsCancellationRequested)
            {
                frameBmp = fallbackBmp;
            }

            if (ct.IsCancellationRequested || _videoLoadGeneration != loadGen ||
                _isTrimMode != startedInTrimMode || _isPlaying || _isShowingScreenshot || _videoInfo == null ||
                !string.Equals(_currentVideoPath, videoPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (frameBmp != null)
            {
                EnterExtractedFrameEditMode(frameBmp, frameIndex);
            }
            else
            {
                MessageBox.Show("無法擷取目前影格，請確認影片檔案仍存在。", "擷取影格失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                MessageBox.Show($"擷取影格失敗：{ex.Message}", "擷取影格失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            if (ReferenceEquals(_captureFrameCts, cts))
            {
                _captureFrameCts = null;
            }
            try { cts.Dispose(); } catch { }
            _isExportingFrame = false;
            UpdateExportFrameButtonsState();
        }
    }

    private void EnterExtractedFrameEditMode(BitmapSource frameBmp, int frameIndex)
    {
        StopPlaybackInternal();
        ExitOcrMode();

        _isEditingExtractedFrame = true;
        _extractedFrameIndex = frameIndex;
        _isShowingScreenshot = true;
        _currentScreenshot = frameBmp;
        _currentScreenshotPath = "";

        ScreenshotImage.Source = frameBmp;
        _updatingUi = true;
        ScreenshotInkCanvas.Strokes.Clear();
        _inkUndoStack.Clear();
        _inkRedoStack.Clear();
        _savedInkAnchor = null;
        UpdateInkUndoRedoButtons();
        _updatingUi = false;
        _hasUnsavedScreenshotEdits = false;

        ScreenshotInfoHudText.Text = $"{frameBmp.PixelWidth}×{frameBmp.PixelHeight} · 影格 F{frameIndex}";
        ExtractedFrameBarLabel.Text = $"影格 F{frameIndex}";

        InitialViewPanel.Visibility = Visibility.Collapsed;
        VideoStageGrid.Visibility = Visibility.Collapsed;
        ScreenshotStageGrid.Visibility = Visibility.Visible;

        PlaybackCommandBar.Visibility = Visibility.Visible;
        TrimCommandBar.Visibility = Visibility.Collapsed;
        PlaybackLeftToolsPanel.Visibility = Visibility.Collapsed;
        ExtractedFrameLeftPanel.Visibility = Visibility.Visible;
        AnnotationToolbar.Visibility = Visibility.Visible;
        SaveButton.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Visible;
        MenuShowCurrentFile.IsEnabled = false;
        UpdateExportFrameButtonsState();

        ShowToast($"已擷取影格 F{frameIndex}，可進行標註、OCR、複製或另存");
    }

    private async void BackToVideoBtn_Click(object sender, RoutedEventArgs e)
    {
        await ExitExtractedFrameEditModeAsync();
    }

    private async Task<bool> ExitExtractedFrameEditModeAsync()
    {
        if (!_isEditingExtractedFrame) return true;
        if (!await ConfirmUnsavedChangesAsync(onlyCheckExtractedFrame: true)) return false;
        ExitExtractedFrameEditModeInternal();
        return true;
    }

    private void ExitExtractedFrameEditModeInternal()
    {
        if (!_isEditingExtractedFrame) return;

        ExitOcrMode();
        _isEditingExtractedFrame = false;
        _extractedFrameIndex = -1;
        _isShowingScreenshot = false;
        _currentScreenshot = null;
        _currentScreenshotPath = "";
        ScreenshotImage.Source = null;

        _updatingUi = true;
        ScreenshotInkCanvas.Strokes.Clear();
        _inkUndoStack.Clear();
        _inkRedoStack.Clear();
        _savedInkAnchor = null;
        UpdateInkUndoRedoButtons();
        _updatingUi = false;
        _hasUnsavedScreenshotEdits = false;

        ScreenshotStageGrid.Visibility = Visibility.Collapsed;
        AnnotationToolbar.Visibility = Visibility.Collapsed;
        ExtractedFrameLeftPanel.Visibility = Visibility.Collapsed;
        PlaybackLeftToolsPanel.Visibility = Visibility.Visible;

        if (_videoInfo != null)
        {
            VideoStageGrid.Visibility = Visibility.Visible;
            PlaybackCommandBar.Visibility = _isTrimMode ? Visibility.Collapsed : Visibility.Visible;
            TrimCommandBar.Visibility = _isTrimMode ? Visibility.Visible : Visibility.Collapsed;
            TrimBtnDivider.Visibility = Visibility.Visible;
            TrimButton.Visibility = Visibility.Visible;
            ExportFrameButton.Visibility = Visibility.Visible;
            SaveButton.Visibility = Visibility.Visible;
            CopyButton.Visibility = Visibility.Visible;
            MenuShowCurrentFile.IsEnabled = !string.IsNullOrEmpty(_currentVideoPath) && File.Exists(_currentVideoPath);
        }
        else
        {
            ResetScreenshotToInitialView();
        }
        UpdateExportFrameButtonsState();
    }

    private async Task PauseAtCurrentPositionAsync()
    {
        if (!_isPlaying) return;
        double posSec = _isHighSpeedPlayback
            ? _highSpeedAnchorSec + _highSpeedStopwatch.Elapsed.TotalSeconds * _exportSpeed
            : VideoPlayer.Position.TotalSeconds;
        StopPlaybackInternal();
        if (_videoInfo != null)
        {
            int f = TimelineViewportMath.ClampPlayheadFrame(
                _videoInfo.TimeToFrame(posSec), _isTrimMode, _trimStartFrame, _trimEndFrame, _videoInfo.TotalFrames);
            await ShowExactFrameAsync(f);
        }
    }

    private async void PlaybackTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isPlaying || _videoInfo == null) return;

        double posSec = _isHighSpeedPlayback
            ? _highSpeedAnchorSec + _highSpeedStopwatch.Elapsed.TotalSeconds * _exportSpeed
            : VideoPlayer.Position.TotalSeconds;
        int f = _videoInfo.TimeToFrame(posSec);

        int prevFrame = _currentFrame;
        double prevViewStart = _timelineViewStart;

        if (_isTrimMode)
        {
            if (f >= _trimEndFrame)
            {
                StopPlaybackInternal();
                await ShowExactFrameAsync(_trimEndFrame);
                return;
            }
            _currentFrame = Math.Clamp(f, _trimStartFrame, _trimEndFrame);
            if (_timelineZoom > 1.001)
            {
                _timelineViewStart = TimelineViewportMath.EnsureFrameVisible(
                    _timelineZoom, _timelineViewStart, _currentFrame, _videoInfo.TotalFrames);
            }
        }
        else
        {
            _currentFrame = Math.Clamp(f, 0, Math.Max(0, _videoInfo.TotalFrames - 1));
        }

        if (_currentFrame != prevFrame || Math.Abs(_timelineViewStart - prevViewStart) > 1e-6)
        {
            _lastDisplayedFrame = _currentFrame;
            UpdateHudAndCounters();
            UpdateTimelineVisuals();
        }

        if (_isHighSpeedPlayback)
        {
            if (_frameCache.TryGetCachedFrame(_currentFrame, out var cached) && cached != null)
            {
                FramePreviewImage.Source = cached;
                FramePreviewImage.Visibility = Visibility.Visible;
            }
            else if (!_highSpeedDecodingFrame && _highSpeedFrameCts != null)
            {
                _highSpeedDecodingFrame = true;
                int targetFrame = _currentFrame;
                var sessionCts = _highSpeedFrameCts;
                var ct = sessionCts.Token;
                try
                {
                    var bmp = await _frameCache.GetFrameAsync(targetFrame, ct);
                    if (!ct.IsCancellationRequested && _isHighSpeedPlayback && ReferenceEquals(sessionCts, _highSpeedFrameCts) && bmp != null)
                    {
                        FramePreviewImage.Source = bmp;
                        FramePreviewImage.Visibility = Visibility.Visible;
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    if (ReferenceEquals(sessionCts, _highSpeedFrameCts))
                        _highSpeedDecodingFrame = false;
                }
            }
        }
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        VideoPlayer.IsMuted = _isMuted;
        VideoPlayer.Volume = VolumeSlider.Value;
        VideoPlayer.SpeedRatio = GetNativeSpeedRatio();
    }

    private async void VideoPlayer_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentVideoPath) || !File.Exists(_currentVideoPath)) return;

        // Avoid infinite retry if proxy itself failed or is already being built
        if (_isBuildingProxy) return;
        if (!string.IsNullOrEmpty(_playbackProxyPath) &&
            string.Equals(_playbackProxySourcePath, _currentVideoPath, StringComparison.OrdinalIgnoreCase))
        {
            StopPlaybackInternal();
            ShowToast("此影片無法使用系統播放器預覽，仍可使用逐幀檢視與匯出");
            return;
        }

        bool wasPlaying = _isPlaying;
        StopPlaybackInternal();

        var sourcePath = _currentVideoPath;
        bool hasAudio = _videoInfo?.HasAudio ?? true;
        CleanupProxyFile();
        _isBuildingProxy = true;
        _proxyCts = new CancellationTokenSource();
        var ct = _proxyCts.Token;

        ShowToast("此影片格式不支援原生播放，正在背景建立相容預覽...");
        string proxyPath = Path.Combine(SettingsService.TempRecordingsDir, $"preview_proxy_{Guid.NewGuid():N}.mp4");

        try
        {
            bool ok = await VideoExportService.CreateCompatiblePreviewAsync(sourcePath, proxyPath, hasAudio, ct);
            if (ct.IsCancellationRequested || !string.Equals(_currentVideoPath, sourcePath, StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(proxyPath)) File.Delete(proxyPath); } catch { }
                return;
            }

            _isBuildingProxy = false;
            if (ok)
            {
                _playbackProxyPath = proxyPath;
                _playbackProxySourcePath = sourcePath;
                AssignVideoPlayerSource(proxyPath);
                ShowToast("相容預覽已就緒");
                if (wasPlaying)
                {
                    StartPlaybackInternal();
                }
            }
            else
            {
                ShowToast("無法建立預覽檔，仍可逐幀檢視與剪輯匯出");
            }
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(proxyPath)) File.Delete(proxyPath); } catch { }
        }
        catch
        {
            _isBuildingProxy = false;
        }
    }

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

        CancelCaptureFrame();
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
        bool hasScreenshot = _isShowingScreenshot &&
                             _hasUnsavedScreenshotEdits &&
                             SettingsService.Current.ConfirmUnsavedScreenshotChanges;
        bool hasVideo = _videoInfo != null &&
                        (_hasUnsavedVideoEdits || (includePendingTrim && HasPendingTrimChanges)) &&
                        SettingsService.Current.ConfirmUnsavedRecordingChanges;
        return hasScreenshot || hasVideo;
    }

    /// <summary>
    /// Exact native Windows 11 Snipping Tool "是否要儲存您的作業？" ContentDialog flow.
    /// Returns true if caller may proceed (saved or user chose 不要儲存), false if user clicked 取消.
    /// </summary>
    public async Task<bool> ConfirmUnsavedChangesAsync(bool onlyCheckPendingTrim = false, bool onlyCheckExtractedFrame = false)
    {
        if (onlyCheckExtractedFrame)
        {
            bool needsFramePrompt = _isEditingExtractedFrame &&
                                    _hasUnsavedScreenshotEdits &&
                                    SettingsService.Current.ConfirmUnsavedScreenshotChanges;
            if (!needsFramePrompt) return true;
            if (_unsavedDialogTcs != null) return false;

            string frameChoice = await ShowUnsavedDialogChoiceAsync();
            if (frameChoice == "Cancel") return false;
            if (frameChoice == "DontSave")
            {
                _hasUnsavedScreenshotEdits = false;
                return true;
            }
            return SaveCurrentMediaInteractive();
        }

        // When leaving the entire session while editing an extracted frame, confirm unsaved frame edits first,
        // then confirm underlying video changes WITHOUT tearing down the extracted-frame session until confirmed.
        if (!onlyCheckPendingTrim && _isEditingExtractedFrame)
        {
            bool deferredDiscardFrameEdits = false;
            if (_hasUnsavedScreenshotEdits && SettingsService.Current.ConfirmUnsavedScreenshotChanges)
            {
                if (_unsavedDialogTcs != null) return false;
                string frameChoice = await ShowUnsavedDialogChoiceAsync();
                if (frameChoice == "Cancel") return false;
                if (frameChoice == "Save")
                {
                    if (!SaveCurrentMediaInteractive()) return false;
                }
                else if (frameChoice == "DontSave")
                {
                    deferredDiscardFrameEdits = true;
                }
            }

            bool hasVideoUnsaved = _videoInfo != null &&
                                   (_hasUnsavedVideoEdits || HasPendingTrimChanges) &&
                                   SettingsService.Current.ConfirmUnsavedRecordingChanges;
            if (!hasVideoUnsaved)
            {
                if (deferredDiscardFrameEdits) _hasUnsavedScreenshotEdits = false;
                return true;
            }

            if (_unsavedDialogTcs != null) return false;
            string videoChoice = await ShowUnsavedDialogChoiceAsync();
            if (videoChoice == "Cancel") return false;
            if (videoChoice == "DontSave")
            {
                _hasUnsavedVideoEdits = false;
                _hasUnsavedScreenshotEdits = false;
                return true;
            }

            // videoChoice == "Save": save the underlying video (trim export if pending, otherwise current video file)
            if (_isTrimMode && HasPendingTrimChanges)
            {
                bool exported = await ExportSaveAsInteractiveAsync();
                if (!exported) return false;
                _lastAppliedStartFrame = _trimStartFrame;
                _lastAppliedEndFrame = _trimEndFrame;
                _lastAppliedSpeed = _exportSpeed;
                _lastAppliedMaxSizeMb = _maxSizeMb;
                _hasUnsavedVideoEdits = false;
            }
            else
            {
                if (!SaveCurrentVideoInteractive()) return false;
            }

            if (deferredDiscardFrameEdits) _hasUnsavedScreenshotEdits = false;
            return true;
        }

        bool needsPrompt = onlyCheckPendingTrim
            ? (HasPendingTrimChanges && SettingsService.Current.ConfirmUnsavedRecordingChanges)
            : HasActiveUnsavedChanges(includePendingTrim: true);

        if (!needsPrompt) return true;
        if (_unsavedDialogTcs != null) return false;

        string choice = await ShowUnsavedDialogChoiceAsync();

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
        if (onlyCheckPendingTrim || (!_isShowingScreenshot && _isTrimMode && HasPendingTrimChanges))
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

    private async Task<string> ShowUnsavedDialogChoiceAsync()
    {
        StopPlaybackInternal();
        if (!IsVisible) Show();
        Activate();

        _unsavedDialogTcs = new TaskCompletionSource<string>();
        UnsavedDialogOverlay.Visibility = Visibility.Visible;
        UnsavedSaveBtn.Focus();

        string choice = await _unsavedDialogTcs.Task;
        UnsavedDialogOverlay.Visibility = Visibility.Collapsed;
        _unsavedDialogTcs = null;
        return choice;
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
        CancelCaptureFrame();
        StopPlaybackInternal();
        SetTrimMode(false);
        FilmstripGrid.Children.Clear();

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

        if (!enabled)
        {
            ResetTimelineZoom();
        }
        else if (_videoInfo != null)
        {
            _currentFrame = TimelineViewportMath.ClampPlayheadFrame(
                _currentFrame, true, _trimStartFrame, _trimEndFrame, _videoInfo.TotalFrames);
        }

        UpdateHudAndCounters();
        UpdateTimelineVisuals();
        UpdateExportEstimate();
    }

    private void ResetTimelineZoom()
    {
        _timelineZoom = 1.0;
        _timelineViewStart = 0.0;
        _isPanningTimeline = false;
        _isDraggingZoomThumb = false;
    }

    // ==================== FRAME STEPPING & TRIM HANDLES ====================

    private async Task StepFramesAsync(int delta)
    {
        if (_videoInfo == null) return;
        if (_isPlaying) StopPlaybackInternal();
        int target = TimelineViewportMath.ClampPlayheadFrame(
            _currentFrame + delta, _isTrimMode, _trimStartFrame, _trimEndFrame, _videoInfo.TotalFrames);
        if (_isTrimMode && _timelineZoom > 1.001)
        {
            _timelineViewStart = TimelineViewportMath.EnsureFrameVisible(
                _timelineZoom, _timelineViewStart, target, _videoInfo.TotalFrames);
        }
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
        var (newStart, newPlayhead) = TimelineViewportMath.ApplyTrimStartChange(
            _currentFrame, _trimEndFrame, _currentFrame, _videoInfo.TotalFrames);
        _trimStartFrame = newStart;
        _currentFrame = newPlayhead;
        UpdateExportEstimate();
        await ShowExactFrameAsync(_currentFrame);
    }

    private async void SetOutAtPlayhead_Click(object sender, RoutedEventArgs e)
    {
        if (_videoInfo == null) return;
        var (newEnd, newPlayhead) = TimelineViewportMath.ApplyTrimEndChange(
            _currentFrame, _trimStartFrame, _currentFrame, _videoInfo.TotalFrames);
        _trimEndFrame = newEnd;
        _currentFrame = newPlayhead;
        UpdateExportEstimate();
        await ShowExactFrameAsync(_currentFrame);
    }

    private async void NudgeInMinus1_Click(object sender, RoutedEventArgs e) => await NudgeTrimStartAsync(-1);
    private async void NudgeInPlus1_Click(object sender, RoutedEventArgs e) => await NudgeTrimStartAsync(+1);
    private async void NudgeOutMinus1_Click(object sender, RoutedEventArgs e) => await NudgeTrimEndAsync(-1);
    private async void NudgeOutPlus1_Click(object sender, RoutedEventArgs e) => await NudgeTrimEndAsync(+1);

    private async Task NudgeTrimStartAsync(int delta)
    {
        if (_videoInfo == null) return;
        if (_isPlaying) StopPlaybackInternal();
        var (newStart, newPlayhead) = TimelineViewportMath.ApplyTrimStartChange(
            _trimStartFrame + delta, _trimEndFrame, _currentFrame, _videoInfo.TotalFrames);
        _trimStartFrame = newStart;
        _currentFrame = newPlayhead;
        UpdateHudAndCounters();
        UpdateTimelineVisuals();
        UpdateExportEstimate();
        await PreviewFrameWithoutMovingPlayheadAsync(_trimStartFrame);
    }

    private async Task NudgeTrimEndAsync(int delta)
    {
        if (_videoInfo == null) return;
        if (_isPlaying) StopPlaybackInternal();
        var (newEnd, newPlayhead) = TimelineViewportMath.ApplyTrimEndChange(
            _trimEndFrame + delta, _trimStartFrame, _currentFrame, _videoInfo.TotalFrames);
        _trimEndFrame = newEnd;
        _currentFrame = newPlayhead;
        UpdateHudAndCounters();
        UpdateTimelineVisuals();
        UpdateExportEstimate();
        await PreviewFrameWithoutMovingPlayheadAsync(_trimEndFrame);
    }

    // ==================== INTERACTIVE TIMELINE ====================

    private double FrameToX(int frame)
    {
        if (_videoInfo == null || _videoInfo.TotalFrames <= 1) return _isTrimMode ? HandleWidth : 7;
        double pad = _isTrimMode ? HandleWidth : 7;
        double zoom = _isTrimMode ? _timelineZoom : 1.0;
        double viewStart = _isTrimMode ? _timelineViewStart : 0.0;
        return TimelineViewportMath.FrameToX(frame, _videoInfo.TotalFrames, TimelineContainer.ActualWidth, pad, zoom, viewStart);
    }

    private int XToFrame(double x)
    {
        if (_videoInfo == null || _videoInfo.TotalFrames <= 1) return 0;
        double pad = _isTrimMode ? HandleWidth : 7;
        double zoom = _isTrimMode ? _timelineZoom : 1.0;
        double viewStart = _isTrimMode ? _timelineViewStart : 0.0;
        return TimelineViewportMath.XToFrame(x, _videoInfo.TotalFrames, TimelineContainer.ActualWidth, pad, zoom, viewStart);
    }

    private void UpdateTimelineVisuals()
    {
        double w = TimelineContainer.ActualWidth;
        if (w <= 24 || _videoInfo == null) return;

        if (_isTrimMode)
        {
            (_timelineZoom, _timelineViewStart) = TimelineViewportMath.ClampViewport(
                _timelineZoom, _timelineViewStart, _videoInfo.TotalFrames);

            bool isZoomed = _timelineZoom > 1.001;
            TimelineZoomBar.Visibility = isZoomed ? Visibility.Visible : Visibility.Collapsed;
            double ovW = ZoomOverviewTrack.ActualWidth > 10 ? ZoomOverviewTrack.ActualWidth : Math.Max(1.0, w - 50.0);

            var layout = TimelineViewportMath.ComputeTrimLayout(
                containerWidth: w,
                overviewWidth: ovW,
                handleWidth: HandleWidth,
                trimStartFrame: _trimStartFrame,
                trimEndFrame: _trimEndFrame,
                currentFrame: _currentFrame,
                totalFrames: _videoInfo.TotalFrames,
                zoom: _timelineZoom,
                viewStart: _timelineViewStart);

            LeftHandle.Visibility = layout.LeftHandleVisible ? Visibility.Visible : Visibility.Collapsed;
            if (layout.LeftHandleVisible) Canvas.SetLeft(LeftHandle, layout.LeftHandleLeft);

            RightHandle.Visibility = layout.RightHandleVisible ? Visibility.Visible : Visibility.Collapsed;
            if (layout.RightHandleVisible) Canvas.SetLeft(RightHandle, layout.RightHandleLeft);

            LeftDimMask.Visibility = layout.LeftDimVisible ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetLeft(LeftDimMask, 0);
            LeftDimMask.Width = layout.LeftDimWidth;

            RightDimMask.Visibility = layout.RightDimVisible ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetLeft(RightDimMask, layout.RightDimLeft);
            RightDimMask.Width = layout.RightDimWidth;

            var railVis = layout.RailVisible ? Visibility.Visible : Visibility.Collapsed;
            TrimTopRail.Visibility = railVis;
            TrimBottomRail.Visibility = railVis;
            Canvas.SetLeft(TrimTopRail, layout.RailLeft);
            TrimTopRail.Width = layout.RailWidth;
            Canvas.SetLeft(TrimBottomRail, layout.RailLeft);
            TrimBottomRail.Width = layout.RailWidth;

            PlayheadLine.Visibility = layout.PlayheadVisible ? Visibility.Visible : Visibility.Collapsed;
            if (layout.PlayheadVisible) Canvas.SetLeft(PlayheadLine, layout.PlayheadLeft);

            FilmstripGrid.Width = layout.FilmstripWidth;
            FilmstripGrid.Margin = new Thickness(layout.FilmstripLeft, 0, 0, 0);

            if (isZoomed)
            {
                Canvas.SetLeft(ZoomMiniTrimRange, layout.MiniTrimLeft);
                ZoomMiniTrimRange.Width = layout.MiniTrimWidth;
                Canvas.SetLeft(ZoomViewportThumb, layout.ScrollThumbLeft);
                ZoomViewportThumb.Width = layout.ScrollThumbWidth;
                ZoomBadgeText.Text = $"{_timelineZoom:0.#}x";
            }
        }
        else
        {
            TimelineZoomBar.Visibility = Visibility.Collapsed;
            LeftHandle.Visibility = Visibility.Collapsed;
            RightHandle.Visibility = Visibility.Collapsed;
            TrimTopRail.Visibility = Visibility.Collapsed;
            TrimBottomRail.Visibility = Visibility.Collapsed;
            LeftDimMask.Visibility = Visibility.Collapsed;
            RightDimMask.Visibility = Visibility.Collapsed;

            double playX = FrameToX(_currentFrame);
            Canvas.SetLeft(SlimProgressFill, 0);
            SlimProgressFill.Width = Math.Max(0, playX);
            Canvas.SetLeft(PlayheadThumb, playX - 7);
        }
    }

    private void TimelineContainer_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTimelineVisuals();
    private void ZoomOverviewTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTimelineVisuals();

    private void TimelineContainer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_isTrimMode || _videoInfo == null || _videoInfo.TotalFrames <= 1) return;

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var pos = e.GetPosition(TimelineContainer);
            (_timelineZoom, _timelineViewStart) = TimelineViewportMath.ZoomAtPixel(
                _timelineZoom,
                _timelineViewStart,
                _videoInfo.TotalFrames,
                TimelineContainer.ActualWidth,
                HandleWidth,
                pos.X,
                e.Delta);
            UpdateTimelineVisuals();
            e.Handled = true;
            return;
        }

        if (_timelineZoom > 1.001)
        {
            _timelineViewStart = TimelineViewportMath.PanByWheel(
                _timelineZoom, _timelineViewStart, _videoInfo.TotalFrames, e.Delta);
            UpdateTimelineVisuals();
            e.Handled = true;
        }
    }

    private void TimelineContainer_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && _isTrimMode && _timelineZoom > 1.001 && _videoInfo != null)
        {
            _isPanningTimeline = true;
            _panLastX = e.GetPosition(TimelineContainer).X;
            TimelineContainer.CaptureMouse();
            e.Handled = true;
        }
    }

    private void TimelineContainer_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && _isPanningTimeline)
        {
            _isPanningTimeline = false;
            TimelineContainer.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private async void TimelineContainer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_videoInfo == null) return;
        if (_isPlaying) StopPlaybackInternal();

        var pos = e.GetPosition(TimelineContainer);
        if (_isTrimMode)
        {
            double lx = FrameToX(_trimStartFrame);
            double rx = FrameToX(_trimEndFrame);
            bool hitLeft = LeftHandle.Visibility == Visibility.Visible && pos.X >= lx - HandleWidth - 6 && pos.X <= lx + 4;
            bool hitRight = RightHandle.Visibility == Visibility.Visible && pos.X >= rx - 4 && pos.X <= rx + HandleWidth + 6;

            if (hitLeft && hitRight)
            {
                // Disambiguate when handles are very close together
                double distLeft = Math.Abs(pos.X - (lx - HandleWidth / 2.0));
                double distRight = Math.Abs(pos.X - (rx + HandleWidth / 2.0));
                hitLeft = distLeft <= distRight;
                hitRight = !hitLeft;
            }

            if (hitLeft)
            {
                _dragMode = TimelineDragMode.LeftHandle;
                _isPreviewingHandle = true;
                TimelineContainer.CaptureMouse();
                return;
            }
            if (hitRight)
            {
                _dragMode = TimelineDragMode.RightHandle;
                _isPreviewingHandle = true;
                TimelineContainer.CaptureMouse();
                return;
            }
        }

        _dragMode = TimelineDragMode.Playhead;
        TimelineContainer.CaptureMouse();
        int targetFrame = TimelineViewportMath.ClampPlayheadFrame(
            XToFrame(pos.X), _isTrimMode, _trimStartFrame, _trimEndFrame, _videoInfo.TotalFrames);
        await ShowExactFrameAsync(targetFrame);
    }

    private async void TimelineContainer_MouseMove(object sender, MouseEventArgs e)
    {
        if (_videoInfo == null) return;

        var pos = e.GetPosition(TimelineContainer);

        if (_isPanningTimeline)
        {
            double dx = pos.X - _panLastX;
            _panLastX = pos.X;
            _timelineViewStart = TimelineViewportMath.PanByPixels(
                _timelineZoom, _timelineViewStart, _videoInfo.TotalFrames, TimelineContainer.ActualWidth, HandleWidth, dx);
            UpdateTimelineVisuals();
            return;
        }

        if (_dragMode == TimelineDragMode.None) return;

        // Edge auto-pan when dragging handles or playhead while zoomed in
        if (_isTrimMode && _timelineZoom > 1.001)
        {
            double w = TimelineContainer.ActualWidth;
            double span = 1.0 / _timelineZoom;
            if (pos.X < HandleWidth + 8)
            {
                _timelineViewStart = Math.Clamp(_timelineViewStart - span * 0.03, 0.0, Math.Max(0.0, 1.0 - span));
            }
            else if (pos.X > w - HandleWidth - 8)
            {
                _timelineViewStart = Math.Clamp(_timelineViewStart + span * 0.03, 0.0, Math.Max(0.0, 1.0 - span));
            }
        }

        int f = XToFrame(pos.X);

        if (_dragMode == TimelineDragMode.LeftHandle)
        {
            var (newStart, newPlayhead) = TimelineViewportMath.ApplyTrimStartChange(
                f, _trimEndFrame, _currentFrame, _videoInfo.TotalFrames);
            _trimStartFrame = newStart;
            _currentFrame = newPlayhead;
            UpdateHudAndCounters();
            UpdateTimelineVisuals();
            UpdateExportEstimate();
            await PreviewFrameWithoutMovingPlayheadAsync(_trimStartFrame);
        }
        else if (_dragMode == TimelineDragMode.RightHandle)
        {
            var (newEnd, newPlayhead) = TimelineViewportMath.ApplyTrimEndChange(
                f, _trimStartFrame, _currentFrame, _videoInfo.TotalFrames);
            _trimEndFrame = newEnd;
            _currentFrame = newPlayhead;
            UpdateHudAndCounters();
            UpdateTimelineVisuals();
            UpdateExportEstimate();
            await PreviewFrameWithoutMovingPlayheadAsync(_trimEndFrame);
        }
        else
        {
            int targetFrame = TimelineViewportMath.ClampPlayheadFrame(
                f, _isTrimMode, _trimStartFrame, _trimEndFrame, _videoInfo.TotalFrames);
            await ShowExactFrameAsync(targetFrame);
        }
    }

    private async void TimelineContainer_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode != TimelineDragMode.None)
        {
            bool wasHandle = _isPreviewingHandle;
            _dragMode = TimelineDragMode.None;
            _isPreviewingHandle = false;
            TimelineContainer.ReleaseMouseCapture();

            if (wasHandle && _videoInfo != null)
            {
                // Restore preview frame to the stationary playhead without moving playhead
                await ShowExactFrameAsync(_currentFrame);
            }
            else if (_videoInfo != null && _videoPreviewZoom > 1.001 && !_isPlaying)
            {
                _ = TryUpgradeToNativeFrameAsync(_currentFrame);
            }
        }
    }

    private void ZoomResetBtn_Click(object sender, RoutedEventArgs e)
    {
        ResetTimelineZoom();
        UpdateTimelineVisuals();
    }

    private void ZoomOverviewTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isTrimMode || _timelineZoom <= 1.001 || _videoInfo == null) return;
        double ovW = ZoomOverviewTrack.ActualWidth;
        if (ovW <= 10) return;

        double x = e.GetPosition(ZoomOverviewTrack).X;
        double thumbLeft = Canvas.GetLeft(ZoomViewportThumb);
        if (double.IsNaN(thumbLeft)) thumbLeft = 0;
        double thumbW = double.IsNaN(ZoomViewportThumb.Width) ? 18 : ZoomViewportThumb.Width;

        if (x >= thumbLeft && x <= thumbLeft + thumbW)
        {
            _zoomThumbDragOffset = x - thumbLeft;
        }
        else
        {
            _zoomThumbDragOffset = thumbW / 2.0;
            UpdateViewStartFromOverviewX(x - _zoomThumbDragOffset, ovW, thumbW);
        }

        _isDraggingZoomThumb = true;
        ZoomOverviewTrack.CaptureMouse();
        e.Handled = true;
    }

    private void ZoomOverviewTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingZoomThumb || _videoInfo == null) return;
        double ovW = ZoomOverviewTrack.ActualWidth;
        if (ovW <= 10) return;

        double x = e.GetPosition(ZoomOverviewTrack).X;
        UpdateViewStartFromOverviewX(x - _zoomThumbDragOffset, ovW, ZoomViewportThumb.Width);
    }

    private void ZoomOverviewTrack_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingZoomThumb)
        {
            _isDraggingZoomThumb = false;
            ZoomOverviewTrack.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void UpdateViewStartFromOverviewX(double desiredThumbLeft, double ovW, double thumbW)
    {
        if (_videoInfo == null || _timelineZoom <= 1.001) return;
        double span = 1.0 / _timelineZoom;
        double maxLeft = Math.Max(1.0, ovW - thumbW);
        double frac = Math.Clamp(desiredThumbLeft / maxLeft, 0.0, 1.0);
        _timelineViewStart = frac * Math.Max(0.0, 1.0 - span);
        UpdateTimelineVisuals();
    }

    // ==================== VIDEO PREVIEW ZOOM & PAN ====================

    private void CancelNativeFrameUpgrade()
    {
        var oldCts = _nativeFrameCts;
        _nativeFrameCts = null;
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }
    }

    private async Task TryUpgradeToNativeFrameAsync(int frameIndex)
    {
        if (_videoInfo == null || _isPlaying || _dragMode != TimelineDragMode.None ||
            _videoPreviewZoom <= 1.001 || !_frameCache.IsPreviewDownscaled)
            return;

        if (_frameCache.TryGetNativeCachedFrame(frameIndex, out var cached) && cached != null)
        {
            if (!_isPlaying && _lastDisplayedFrame == frameIndex && _videoPreviewZoom > 1.001)
            {
                FramePreviewImage.Source = cached;
                FramePreviewImage.Visibility = Visibility.Visible;
            }
            return;
        }

        CancelNativeFrameUpgrade();
        var cts = new CancellationTokenSource();
        _nativeFrameCts = cts;
        var ct = cts.Token;

        try
        {
            var nativeBmp = await _frameCache.GetNativeFrameAsync(frameIndex, ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(cts, _nativeFrameCts) &&
                !_isPlaying && _lastDisplayedFrame == frameIndex && _videoPreviewZoom > 1.001 && nativeBmp != null)
            {
                FramePreviewImage.Source = nativeBmp;
                FramePreviewImage.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void ResetVideoPreviewZoom()
    {
        CancelNativeFrameUpgrade();
        _isPanningVideo = false;
        if (VideoZoomScrollViewer != null && VideoZoomScrollViewer.IsMouseCaptured)
            VideoZoomScrollViewer.ReleaseMouseCapture();
        _videoPreviewZoom = MinVideoPreviewZoom;
        UpdateVideoZoomLayout();
    }

    private void SetVideoPreviewZoom(double targetZoom, Point? anchorInViewport = null)
    {
        double clamped = Math.Clamp(Math.Round(targetZoom, 3), MinVideoPreviewZoom, MaxVideoPreviewZoom);
        if (Math.Abs(clamped - 1.0) < 0.01) clamped = 1.0;

        bool wasZoomed = _videoPreviewZoom > 1.001;
        _videoPreviewZoom = clamped;
        if (_videoPreviewZoom <= 1.001)
        {
            CancelNativeFrameUpgrade();
            _isPanningVideo = false;
            if (VideoZoomScrollViewer.IsMouseCaptured)
                VideoZoomScrollViewer.ReleaseMouseCapture();
        }

        UpdateVideoZoomLayout(anchorInViewport);

        if (_videoPreviewZoom > 1.001 && !wasZoomed && !_isPlaying && _videoInfo != null)
        {
            _ = TryUpgradeToNativeFrameAsync(_lastDisplayedFrame);
        }
    }

    private void StepVideoPreviewZoom(bool zoomIn)
    {
        if (_videoInfo == null) return;
        double next = _videoPreviewZoom;
        if (zoomIn)
        {
            next = MaxVideoPreviewZoom;
            foreach (var s in VideoPreviewZoomSteps)
            {
                if (s > _videoPreviewZoom + 0.02) { next = s; break; }
            }
        }
        else
        {
            next = MinVideoPreviewZoom;
            for (int i = VideoPreviewZoomSteps.Length - 1; i >= 0; i--)
            {
                if (VideoPreviewZoomSteps[i] < _videoPreviewZoom - 0.02) { next = VideoPreviewZoomSteps[i]; break; }
            }
        }
        SetVideoPreviewZoom(next);
    }

    private void UpdateVideoZoomLayout(Point? anchorInViewport = null)
    {
        if (VideoZoomScrollViewer == null || VideoZoomContent == null) return;

        // Always compute the 100% fit baseline from the ScrollViewer's stable outer dimensions
        // so scrollbar appearance/disappearance never shrinks or drifts the 100% fit size.
        double baseW = VideoZoomScrollViewer.ActualWidth;
        double baseH = VideoZoomScrollViewer.ActualHeight;

        if (_videoInfo == null || baseW <= 1 || baseH <= 1)
        {
            VideoZoomScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            VideoZoomScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            VideoZoomContent.Width = double.NaN;
            VideoZoomContent.Height = double.NaN;
            UpdateVideoZoomUiControls();
            return;
        }

        double aspect = (double)Math.Max(1, _videoInfo.Width) / Math.Max(1, _videoInfo.Height);
        double fitW = baseW;
        double fitH = fitW / aspect;
        if (fitH > baseH)
        {
            fitH = baseH;
            fitW = fitH * aspect;
        }

        if (_videoPreviewZoom <= 1.001)
        {
            VideoZoomScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            VideoZoomScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            VideoZoomContent.Width = Math.Max(1.0, Math.Floor(fitW));
            VideoZoomContent.Height = Math.Max(1.0, Math.Floor(fitH));
            VideoZoomScrollViewer.ScrollToHorizontalOffset(0);
            VideoZoomScrollViewer.ScrollToVerticalOffset(0);
            UpdateVideoZoomUiControls();
            return;
        }

        double prevVpW = VideoZoomScrollViewer.ViewportWidth > 1 ? VideoZoomScrollViewer.ViewportWidth : baseW;
        double prevVpH = VideoZoomScrollViewer.ViewportHeight > 1 ? VideoZoomScrollViewer.ViewportHeight : baseH;
        double oldW = VideoZoomContent.ActualWidth > 1 ? VideoZoomContent.ActualWidth : fitW;
        double oldH = VideoZoomContent.ActualHeight > 1 ? VideoZoomContent.ActualHeight : fitH;
        double anchorX = anchorInViewport?.X ?? (prevVpW / 2.0);
        double anchorY = anchorInViewport?.Y ?? (prevVpH / 2.0);

        double oldOffsetX = oldW < prevVpW ? (prevVpW - oldW) / 2.0 : 0.0;
        double oldOffsetY = oldH < prevVpH ? (prevVpH - oldH) / 2.0 : 0.0;
        double normX = Math.Clamp((VideoZoomScrollViewer.HorizontalOffset + anchorX - oldOffsetX) / oldW, 0.0, 1.0);
        double normY = Math.Clamp((VideoZoomScrollViewer.VerticalOffset + anchorY - oldOffsetY) / oldH, 0.0, 1.0);

        VideoZoomScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        VideoZoomScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        double newW = Math.Max(1.0, Math.Round(fitW * _videoPreviewZoom));
        double newH = Math.Max(1.0, Math.Round(fitH * _videoPreviewZoom));
        VideoZoomContent.Width = newW;
        VideoZoomContent.Height = newH;

        VideoZoomScrollViewer.UpdateLayout();
        double newVpW = VideoZoomScrollViewer.ViewportWidth > 1 ? VideoZoomScrollViewer.ViewportWidth : baseW;
        double newVpH = VideoZoomScrollViewer.ViewportHeight > 1 ? VideoZoomScrollViewer.ViewportHeight : baseH;
        double maxH = Math.Max(0.0, newW - newVpW);
        double maxV = Math.Max(0.0, newH - newVpH);
        double targetAnchorX = anchorInViewport?.X ?? (newVpW / 2.0);
        double targetAnchorY = anchorInViewport?.Y ?? (newVpH / 2.0);
        double targetH = Math.Clamp(normX * newW - targetAnchorX, 0.0, maxH);
        double targetV = Math.Clamp(normY * newH - targetAnchorY, 0.0, maxV);
        VideoZoomScrollViewer.ScrollToHorizontalOffset(targetH);
        VideoZoomScrollViewer.ScrollToVerticalOffset(targetV);

        UpdateVideoZoomUiControls();
    }

    private void UpdateVideoZoomUiControls()
    {
        if (VideoZoomBadgeText != null)
            VideoZoomBadgeText.Text = $"{Math.Round(_videoPreviewZoom * 100):0}%";
        if (VideoZoomOutBtn != null)
            VideoZoomOutBtn.IsEnabled = _videoPreviewZoom > MinVideoPreviewZoom + 0.001;
        if (VideoZoomInBtn != null)
            VideoZoomInBtn.IsEnabled = _videoPreviewZoom < MaxVideoPreviewZoom - 0.001;
        if (VideoZoomContent != null)
            VideoZoomContent.Cursor = _videoPreviewZoom > 1.001 ? Cursors.SizeAll : Cursors.Arrow;
    }

    private static bool IsInsideScrollBar(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Primitives.ScrollBar) return true;
            if (source is Visual or System.Windows.Media.Media3D.Visual3D)
                source = VisualTreeHelper.GetParent(source);
            else
                source = LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void VideoZoomOutBtn_Click(object sender, RoutedEventArgs e) => StepVideoPreviewZoom(zoomIn: false);
    private void VideoZoomInBtn_Click(object sender, RoutedEventArgs e) => StepVideoPreviewZoom(zoomIn: true);
    private void VideoZoomResetBtn_Click(object sender, RoutedEventArgs e) => ResetVideoPreviewZoom();

    private void VideoZoomScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_videoInfo != null && !_isShowingScreenshot)
            UpdateVideoZoomLayout();
    }

    private void VideoZoomScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_videoInfo == null || _isShowingScreenshot) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            double factor = e.Delta > 0 ? 1.25 : (1.0 / 1.25);
            var anchor = e.GetPosition(VideoZoomScrollViewer);
            SetVideoPreviewZoom(_videoPreviewZoom * factor, anchor);
        }
    }

    private void VideoZoomScrollViewer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_videoInfo == null || _isShowingScreenshot) return;
        if (IsInsideScrollBar(e.OriginalSource as DependencyObject)) return;

        if (e.ClickCount == 2)
        {
            e.Handled = true;
            if (_videoPreviewZoom > 1.001)
                ResetVideoPreviewZoom();
            else
                SetVideoPreviewZoom(2.0, e.GetPosition(VideoZoomScrollViewer));
            return;
        }

        if (_videoPreviewZoom > 1.001)
        {
            _isPanningVideo = true;
            _videoPanStartPoint = e.GetPosition(VideoZoomScrollViewer);
            _videoPanStartHOffset = VideoZoomScrollViewer.HorizontalOffset;
            _videoPanStartVOffset = VideoZoomScrollViewer.VerticalOffset;
            VideoZoomScrollViewer.CaptureMouse();
            e.Handled = true;
        }
    }

    private void VideoZoomScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanningVideo || e.LeftButton != MouseButtonState.Pressed) return;
        var cur = e.GetPosition(VideoZoomScrollViewer);
        double dx = cur.X - _videoPanStartPoint.X;
        double dy = cur.Y - _videoPanStartPoint.Y;
        VideoZoomScrollViewer.ScrollToHorizontalOffset(
            Math.Clamp(_videoPanStartHOffset - dx, 0.0, VideoZoomScrollViewer.ScrollableWidth));
        VideoZoomScrollViewer.ScrollToVerticalOffset(
            Math.Clamp(_videoPanStartVOffset - dy, 0.0, VideoZoomScrollViewer.ScrollableHeight));
    }

    private void VideoZoomScrollViewer_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanningVideo) return;
        _isPanningVideo = false;
        if (VideoZoomScrollViewer.IsMouseCaptured)
            VideoZoomScrollViewer.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void VideoZoomScrollViewer_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _isPanningVideo = false;
    }

    // ==================== SPEED & MAX FILE SIZE ====================

    private void SetSpeed(double speed)
    {
        double prevSpeed = _exportSpeed;
        _exportSpeed = Math.Clamp(speed, VideoExportService.MinSpeed, VideoExportService.MaxSpeed);
        _updatingUi = true;
        Spd05Btn.IsChecked = Math.Abs(_exportSpeed - 0.5) < 0.001;
        Spd10Btn.IsChecked = Math.Abs(_exportSpeed - 1.0) < 0.001;
        Spd15Btn.IsChecked = Math.Abs(_exportSpeed - 1.5) < 0.001;
        Spd20Btn.IsChecked = Math.Abs(_exportSpeed - 2.0) < 0.001;
        CustomSpeedBox.Text = _exportSpeed.ToString("0.##", CultureInfo.InvariantCulture);
        _updatingUi = false;

        ApplyPlaybackSpeedChange(prevSpeed);
        UpdateExportEstimate();
    }

    private void ApplyPlaybackSpeedChange(double previousSpeed)
    {
        if (_videoInfo == null) return;
        if (!_isPlaying)
        {
            VideoPlayer.SpeedRatio = GetNativeSpeedRatio();
            return;
        }

        bool wantHighSpeed = ShouldUseHighSpeedPlayback();
        if (wantHighSpeed != _isHighSpeedPlayback)
        {
            double curSec = _isHighSpeedPlayback
                ? _highSpeedAnchorSec + _highSpeedStopwatch.Elapsed.TotalSeconds * previousSpeed
                : VideoPlayer.Position.TotalSeconds;
            _currentFrame = TimelineViewportMath.ClampPlayheadFrame(
                _videoInfo.TimeToFrame(curSec), _isTrimMode, _trimStartFrame, _trimEndFrame, _videoInfo.TotalFrames);
            StopPlaybackInternal();
            StartPlaybackInternal();
        }
        else if (_isHighSpeedPlayback)
        {
            _highSpeedAnchorSec = _highSpeedAnchorSec + _highSpeedStopwatch.Elapsed.TotalSeconds * previousSpeed;
            _highSpeedStopwatch.Restart();
        }
        else
        {
            VideoPlayer.SpeedRatio = GetNativeSpeedRatio();
        }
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
        if (double.TryParse(CustomSpeedBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var spd) &&
            spd >= VideoExportService.MinSpeed && spd <= VideoExportService.MaxSpeed)
        {
            double prevSpeed = _exportSpeed;
            _exportSpeed = spd;
            _updatingUi = true;
            Spd05Btn.IsChecked = Math.Abs(spd - 0.5) < 0.001;
            Spd10Btn.IsChecked = Math.Abs(spd - 1.0) < 0.001;
            Spd15Btn.IsChecked = Math.Abs(spd - 1.5) < 0.001;
            Spd20Btn.IsChecked = Math.Abs(spd - 2.0) < 0.001;
            _updatingUi = false;
            ApplyPlaybackSpeedChange(prevSpeed);
            UpdateExportEstimate();
        }
    }

    private void CustomSpeedBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _updatingUi = true;
        CustomSpeedBox.Text = _exportSpeed.ToString("0.##", CultureInfo.InvariantCulture);
        _updatingUi = false;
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

    private (bool includeAudio, int volumePercent, string label) GetCurrentExportAudioState(bool sourceHasAudio)
    {
        if (!sourceHasAudio)
            return (false, 0, "無音訊");

        double vol = VolumeSlider != null ? Math.Clamp(VolumeSlider.Value, 0.0, 1.0) : 1.0;
        int volPct = (int)Math.Round(vol * 100.0);
        if (_isMuted || volPct == 0)
            return (false, 0, "音量：靜音");

        return (true, volPct, $"音量：{volPct}%");
    }

    private void UpdateExportEstimate()
    {
        if (_videoInfo == null || ExportEstimateText == null) return;
        int selFrames = Math.Max(1, _trimEndFrame - _trimStartFrame + 1);
        double selDur = Math.Max(0.02, selFrames / _videoInfo.Fps);

        var (includeAudio, _, volLabel) = GetCurrentExportAudioState(_videoInfo.HasAudio);
        var (outDur, vKbps, aKbps) = VideoExportService.EstimateOutput(selDur, _exportSpeed, _maxSizeMb, includeAudio);
        if (_maxSizeMb <= 0)
        {
            ExportEstimateText.Text = $"預估輸出：{outDur:F2} 秒 · {_exportSpeed:0.##}x · {_videoInfo.Fps:F0} fps 高品質輸出 · {volLabel}";
        }
        else
        {
            string brText = vKbps >= 1000 ? $"{vKbps / 1000.0:F2} Mbps" : $"{vKbps} kbps";
            string audioPart = includeAudio ? $" + 音訊 {aKbps}k" : "（靜音）";
            ExportEstimateText.Text = $"預估輸出：{outDur:F2} 秒 · 2-Pass 嚴格上限 ≤ {_maxSizeMb:0.##} MB（視訊 ~{brText}{audioPart}） · {volLabel}";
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

        bool overwroteOriginal = !string.IsNullOrEmpty(_originalVideoPath) &&
            string.Equals(Path.GetFullPath(dlg.FileName), Path.GetFullPath(_originalVideoPath), StringComparison.OrdinalIgnoreCase);

        var res = await RunExportFlowAsync(dlg.FileName);
        if (res.Success)
        {
            if (overwroteOriginal)
            {
                SetSpeed(1.0);
                SetMaxSize(0);
                _lastAppliedStartFrame = 0;
                _lastAppliedEndFrame = Math.Max(0, (_originalVideoInfo?.TotalFrames ?? 1) - 1);
                _lastAppliedSpeed = 1.0;
                _lastAppliedMaxSizeMb = 0;
            }
            else
            {
                _lastAppliedStartFrame = _trimStartFrame;
                _lastAppliedEndFrame = _trimEndFrame;
                _lastAppliedSpeed = _exportSpeed;
                _lastAppliedMaxSizeMb = _maxSizeMb;
            }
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

        bool overwritingOpenFile =
            (!string.IsNullOrEmpty(_currentVideoPath) && string.Equals(Path.GetFullPath(_currentVideoPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(_originalVideoPath) && string.Equals(Path.GetFullPath(_originalVideoPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase));
        if (overwritingOpenFile)
        {
            CloseVideoPlayerInternal();
        }

        double startSec = srcInfo.FrameToTime(_trimStartFrame);
        double endSec = Math.Min(srcInfo.DurationSeconds, (_trimEndFrame + 1) / srcInfo.Fps);
        if (endSec <= startSec) endSec = Math.Min(srcInfo.DurationSeconds, startSec + srcInfo.FrameDurationMs / 1000.0);

        var (_, _, volLabel) = GetCurrentExportAudioState(srcInfo.HasAudio);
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
            PreferNvenc = SettingsService.Current.PreferHardwareEncoding,
            AudioVolume = VolumeSlider != null ? Math.Clamp(VolumeSlider.Value, 0.0, 1.0) : 1.0,
            MuteAudio = _isMuted
        };

        _exportCts = new CancellationTokenSource();
        ExportOverlay.Visibility = Visibility.Visible;
        ExportProgressBar.Value = 0;
        ExportStatusText.Text = "正在處理影片...";
        ExportDetailText.Text = $"{FormatTimeMs(startSec)} – {FormatTimeMs(endSec)} · {_exportSpeed:0.##}x · {volLabel}" +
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

        if (overwritingOpenFile && res.Success && File.Exists(outputPath))
        {
            CleanupProxyFile();
            try
            {
                var updatedInfo = await FrameCacheService.ProbeAsync(outputPath);
                if (string.Equals(Path.GetFullPath(_originalVideoPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
                {
                    _originalVideoInfo = updatedInfo;
                    _lastAppliedStartFrame = 0;
                    _lastAppliedEndFrame = Math.Max(0, updatedInfo.TotalFrames - 1);
                    _trimStartFrame = 0;
                    _trimEndFrame = _lastAppliedEndFrame;
                }
                await LoadVideoIntoPlayerAsync(outputPath, updatedInfo, initialFrame: 0, loadFilmstrip: _isTrimMode);
            }
            catch { }
        }
        else if (overwritingOpenFile && !string.IsNullOrEmpty(_currentVideoPath) && File.Exists(_currentVideoPath))
        {
            AssignVideoPlayerSource(GetActiveMediaElementPath(_currentVideoPath));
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
            SettingsService.Current.SetActiveCaptureMode(SettingsService.Current.IsRecordingMode, mode);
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
            Filter = "影片與圖片 (*.mp4;*.mkv;*.mov;*.webm;*.avi;*.png;*.jpg;*.jpeg;*.bmp)|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.png;*.jpg;*.jpeg;*.bmp|所有檔案 (*.*)|*.*",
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

    private async void SaveAsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isShowingScreenshot && _isTrimMode && _videoInfo != null)
        {
            await ExportSaveAsInteractiveAsync();
            return;
        }
        SaveCurrentMediaInteractive();
    }

    private bool SaveCurrentMediaInteractive()
    {
        if (_isShowingScreenshot && _currentScreenshot != null)
        {
            string defaultFileName;
            string dialogTitle;
            string filter;
            if (_isEditingExtractedFrame)
            {
                string baseName = Path.GetFileNameWithoutExtension(_currentVideoPath);
                if (string.IsNullOrWhiteSpace(baseName)) baseName = "螢幕錄製";
                defaultFileName = $"{baseName}_F{Math.Max(0, _extractedFrameIndex)}.png";
                dialogTitle = "另存擷取影格";
                filter = "PNG 圖片 (*.png)|*.png|JPEG 圖片 (*.jpg;*.jpeg)|*.jpg;*.jpeg";
            }
            else
            {
                defaultFileName = $"螢幕擷取畫面_{DateTime.Now:yyyyMMdd_HHmmss}.png";
                dialogTitle = "另存截圖";
                filter = "PNG 圖片 (*.png)|*.png";
            }

            var imgDlg = new SaveFileDialog
            {
                Title = dialogTitle,
                Filter = filter,
                FileName = defaultFileName,
                InitialDirectory = Directory.Exists(SettingsService.Current.LastSaveAsFolder)
                    ? SettingsService.Current.LastSaveAsFolder
                    : SettingsService.Current.AutoSaveScreenshotsFolder
            };
            if (imgDlg.ShowDialog(this) == true)
            {
                try
                {
                    var finalBmp = RenderAnnotatedScreenshot();
                    var ext = Path.GetExtension(imgDlg.FileName).ToLowerInvariant();
                    if (ext is ".jpg" or ".jpeg")
                    {
                        var jpeg = new JpegBitmapEncoder { QualityLevel = 95 };
                        jpeg.Frames.Add(BitmapFrame.Create(finalBmp));
                        using var fs = File.Create(imgDlg.FileName);
                        jpeg.Save(fs);
                    }
                    else
                    {
                        ScreenshotService.SavePng(finalBmp, imgDlg.FileName);
                    }
                    _currentScreenshotPath = imgDlg.FileName;
                    _savedInkAnchor = _inkUndoStack.Count > 0 ? _inkUndoStack.Peek() : null;
                    _hasUnsavedScreenshotEdits = false;
                    MenuShowCurrentFile.IsEnabled = true;
                    SettingsService.Current.LastSaveAsFolder = Path.GetDirectoryName(imgDlg.FileName) ?? SettingsService.Current.LastSaveAsFolder;
                    SettingsService.Save();
                    ShowToast($"已儲存：{Path.GetFileName(imgDlg.FileName)}");
                    return true;
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"儲存截圖失敗：{ex.Message}", "儲存失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }
            }
            return false;
        }

        return SaveCurrentVideoInteractive();
    }

    private bool SaveCurrentVideoInteractive()
    {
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
        UpdateExportEstimate();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VideoPlayer != null) VideoPlayer.Volume = e.NewValue;
        UpdateVolumeGlyphs();
        UpdateExportEstimate();
    }

    private void UpdateVolumeGlyphs()
    {
        if (VolumeIcon == null || FlyoutMuteIcon == null) return;
        double vol = VolumeSlider != null ? Math.Clamp(VolumeSlider.Value, 0.0, 1.0) : 1.0;
        bool muted = _isMuted || (int)Math.Round(vol * 100.0) == 0;
        string g = muted ? "\uE74F" : "\uE767";
        VolumeIcon.Text = g;
        FlyoutMuteIcon.Text = g;
        if (VolumePercentText != null)
        {
            VolumePercentText.Text = muted ? "靜音" : $"{(int)Math.Round(vol * 100.0)}%";
        }
    }

    // ==================== OCR / TEXT ACTIONS ====================

    private async void TextOcrToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (TextOcrToggleBtn.IsChecked != true)
        {
            ExitOcrMode();
            return;
        }

        if (!_isShowingScreenshot || _currentScreenshot == null)
        {
            TextOcrToggleBtn.IsChecked = false;
            return;
        }

        try { _ocrCts?.Cancel(); _ocrCts?.Dispose(); } catch { }
        _ocrCts = new CancellationTokenSource();
        var ct = _ocrCts.Token;

        OcrToolbarBanner.Visibility = Visibility.Visible;
        OcrEngineBadge.Visibility = Visibility.Collapsed;
        OcrCopyAllBtn.IsEnabled = false;
        OcrStatusText.Text = "正在辨識文字...";
        OcrTextPanel.Visibility = Visibility.Collapsed;
        ScreenshotOcrCanvas.Children.Clear();
        ScreenshotOcrCanvas.Visibility = Visibility.Visible;
        ScreenshotInkCanvas.IsHitTestVisible = false;

        try
        {
            var bmp = RenderAnnotatedScreenshot();
            var result = await OcrService.RecognizeAsync(bmp, ct);
            if (ct.IsCancellationRequested || !_isShowingScreenshot || TextOcrToggleBtn.IsChecked != true)
                return;

            _lastOcrResult = result;
            OcrEngineBadgeText.Text = result.EngineName;
            OcrEngineBadge.Visibility = Visibility.Visible;

            if (!result.Success)
            {
                OcrStatusText.Text = result.ErrorMessage ?? "文字辨識失敗";
                OcrCopyAllBtn.IsEnabled = false;
                return;
            }

            if (result.Lines.Count == 0 || string.IsNullOrWhiteSpace(result.FullText))
            {
                OcrStatusText.Text = "未偵測到文字";
                OcrCopyAllBtn.IsEnabled = false;
                return;
            }

            OcrStatusText.Text = $"已辨識 {result.Lines.Count} 行文字";
            OcrCopyAllBtn.IsEnabled = true;
            OcrResultTextBox.Text = result.FullText;
            OcrTextPanel.Visibility = Visibility.Visible;
            RenderOcrHighlights(result, bmp.PixelWidth, bmp.PixelHeight);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                OcrStatusText.Text = $"辨識錯誤：{ex.Message}";
        }
    }

    private void RenderOcrHighlights(OcrRecognitionResult result, int imgPxW, int imgPxH)
    {
        ScreenshotOcrCanvas.Children.Clear();
        double canvasW = ScreenshotOcrCanvas.ActualWidth > 0 ? ScreenshotOcrCanvas.ActualWidth : ScreenshotImage.ActualWidth;
        double canvasH = ScreenshotOcrCanvas.ActualHeight > 0 ? ScreenshotOcrCanvas.ActualHeight : ScreenshotImage.ActualHeight;
        if (imgPxW <= 0 || imgPxH <= 0 || canvasW <= 0 || canvasH <= 0) return;

        double scaleX = canvasW / imgPxW;
        double scaleY = canvasH / imgPxH;

        var defaultBg = new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
        var defaultBorder = new SolidColorBrush(Color.FromArgb(0xAA, 0x60, 0xCD, 0xFF));
        var hoverBg = new SolidColorBrush(Color.FromArgb(0x66, 0x60, 0xCD, 0xFF));
        var activeBg = new SolidColorBrush(Color.FromArgb(0x88, 0x00, 0x78, 0xD4));
        defaultBg.Freeze();
        defaultBorder.Freeze();
        hoverBg.Freeze();
        activeBg.Freeze();

        foreach (var line in result.Lines)
        {
            if (line.BoundsPx.IsEmpty || line.BoundsPx.Width <= 0 || line.BoundsPx.Height <= 0) continue;

            string lineText = line.Text;
            var box = new Border
            {
                Width = Math.Max(8, line.BoundsPx.Width * scaleX + 4),
                Height = Math.Max(8, line.BoundsPx.Height * scaleY + 2),
                Background = defaultBg,
                BorderBrush = defaultBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Cursor = Cursors.IBeam,
                ToolTip = $"{lineText}\n（點擊複製此行）"
            };

            Canvas.SetLeft(box, Math.Max(0, line.BoundsPx.Left * scaleX - 2));
            Canvas.SetTop(box, Math.Max(0, line.BoundsPx.Top * scaleY - 1));

            box.MouseEnter += (_, _) =>
            {
                if (!ReferenceEquals(box.Background, activeBg))
                    box.Background = hoverBg;
            };
            box.MouseLeave += (_, _) =>
            {
                if (!ReferenceEquals(box.Background, activeBg))
                    box.Background = defaultBg;
            };
            box.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                foreach (UIElement child in ScreenshotOcrCanvas.Children)
                {
                    if (child is Border b) b.Background = defaultBg;
                }
                box.Background = activeBg;
                ClipboardService.TrySetText(lineText);
                ShowToast($"已複製：{lineText}");
            };

            ScreenshotOcrCanvas.Children.Add(box);
        }
    }

    private void OcrCopyAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_lastOcrResult == null || _lastOcrResult.Lines.Count == 0) return;
        string text = OcrService.FormatJoinedText(
            _lastOcrResult.Lines.Select(l => l.Text),
            SettingsService.Current.OcrRemoveLineBreaks);
        if (string.IsNullOrEmpty(text)) return;
        ClipboardService.TrySetText(text);
        ShowToast($"已複製全部 {_lastOcrResult.Lines.Count} 行文字");
    }

    private void OcrCloseBtn_Click(object sender, RoutedEventArgs e) => ExitOcrMode();

    private void ExitOcrMode()
    {
        try { _ocrCts?.Cancel(); _ocrCts?.Dispose(); } catch { }
        _ocrCts = null;
        _lastOcrResult = null;
        if (TextOcrToggleBtn != null) TextOcrToggleBtn.IsChecked = false;
        if (ScreenshotOcrCanvas != null)
        {
            ScreenshotOcrCanvas.Children.Clear();
            ScreenshotOcrCanvas.Visibility = Visibility.Collapsed;
        }
        if (ScreenshotInkCanvas != null) ScreenshotInkCanvas.IsHitTestVisible = true;
        if (OcrToolbarBanner != null) OcrToolbarBanner.Visibility = Visibility.Collapsed;
        if (OcrResultTextBox != null) OcrResultTextBox.Text = "";
        if (OcrTextPanel != null) OcrTextPanel.Visibility = Visibility.Collapsed;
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
        if (ctrl && (e.Key == Key.D0 || e.Key == Key.NumPad0))
        {
            if (!_isShowingScreenshot && _isTrimMode && _timelineZoom > 1.001)
            {
                e.Handled = true;
                ResetTimelineZoom();
                UpdateTimelineVisuals();
                return;
            }
            if (!_isShowingScreenshot && _videoInfo != null && _videoPreviewZoom > 1.001)
            {
                e.Handled = true;
                ResetVideoPreviewZoom();
                return;
            }
        }
        if (ctrl && !_isShowingScreenshot && _videoInfo != null)
        {
            if (e.Key == Key.Add || e.Key == Key.OemPlus)
            {
                e.Handled = true;
                StepVideoPreviewZoom(zoomIn: true);
                return;
            }
            if (e.Key == Key.Subtract || e.Key == Key.OemMinus)
            {
                e.Handled = true;
                StepVideoPreviewZoom(zoomIn: false);
                return;
            }
        }
        if (ctrl && e.Key == Key.C) { e.Handled = true; CopyBtn_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.Z && _isShowingScreenshot) { e.Handled = true; UndoInkBtn_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.Y && _isShowingScreenshot) { e.Handled = true; RedoInkBtn_Click(this, new RoutedEventArgs()); return; }

        if (_isShowingScreenshot && e.Key == Key.Escape &&
            (TextOcrToggleBtn.IsChecked == true || OcrToolbarBanner.Visibility == Visibility.Visible))
        {
            e.Handled = true;
            ExitOcrMode();
            return;
        }

        if (_isEditingExtractedFrame && e.Key == Key.Escape)
        {
            e.Handled = true;
            await ExitExtractedFrameEditModeAsync();
            return;
        }

        if (_isTrimMode && e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelTrimBtn_Click(this, new RoutedEventArgs());
            return;
        }

        if (_isShowingScreenshot || _videoInfo == null) return;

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

    public void CancelIdleMemoryTrim()
    {
        var cts = Interlocked.Exchange(ref _idleTrimCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
    }

    public void ScheduleIdleMemoryTrim()
    {
        CancelIdleMemoryTrim();
        var cts = new CancellationTokenSource();
        _idleTrimCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;

                OcrService.ReleaseIdleResources();
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                TryTrimWorkingSet();
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private static void TryTrimWorkingSet()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            SetProcessWorkingSetSizeEx(proc.Handle, new IntPtr(-1), new IntPtr(-1), 0);
        }
        catch { }
    }

    /// <summary>
    /// Updates the hidden window to remember a background-saved screenshot path without pinning
    /// the decoded bitmap in memory while minimized to the system tray.
    /// </summary>
    public void CancelPendingRehydrate()
    {
        CancelIdleMemoryTrim();
        _needsRehydrateOnShow = false;
    }

    public void SetDeferredScreenshotPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        CancelCaptureFrame();
        _videoLoadGeneration++;
        _isTrimMode = false;
        _isEditingExtractedFrame = false;
        _extractedFrameIndex = -1;
        ExtractedFrameLeftPanel.Visibility = Visibility.Collapsed;
        PlaybackLeftToolsPanel.Visibility = Visibility.Visible;
        CloseVideoPlayerInternal();
        CleanupProxyFile();
        _frameCache.Clear();
        FramePreviewImage.Source = null;
        FilmstripGrid.Children.Clear();
        ExitOcrMode();

        _currentVideoPath = "";
        _originalVideoPath = "";
        _activePlaybackPath = "";
        _videoInfo = null;
        _originalVideoInfo = null;

        _isShowingScreenshot = true;
        _currentScreenshot = null;
        _currentScreenshotPath = path;
        ScreenshotImage.Source = null;
        _updatingUi = true;
        ScreenshotInkCanvas.Strokes.Clear();
        _inkUndoStack.Clear();
        _inkRedoStack.Clear();
        _savedInkAnchor = null;
        UpdateInkUndoRedoButtons();
        _updatingUi = false;
        _hasUnsavedScreenshotEdits = false;
        _hasUnsavedVideoEdits = false;
        _needsRehydrateOnShow = true;
    }

    private void DehydrateForTray()
    {
        CancelCaptureFrame();
        _videoLoadGeneration++;
        CloseVideoPlayerInternal();
        try { _frameLoadCts?.Cancel(); _frameLoadCts?.Dispose(); } catch { }
        _frameLoadCts = null;
        try { _filmstripCts?.Cancel(); _filmstripCts?.Dispose(); } catch { }
        _filmstripCts = null;

        _frameCache.Clear();
        FramePreviewImage.Source = null;
        FilmstripGrid.Children.Clear();
        ExitOcrMode();

        if (_isEditingExtractedFrame)
        {
            // Discard temporary extracted frame buffer and keep the underlying video session for rehydration.
            ExitExtractedFrameEditModeInternal();
        }

        if (_isShowingScreenshot)
        {
            _currentScreenshot = null;
            ScreenshotImage.Source = null;
            _updatingUi = true;
            ScreenshotInkCanvas.Strokes.Clear();
            _inkUndoStack.Clear();
            _inkRedoStack.Clear();
            _savedInkAnchor = null;
            UpdateInkUndoRedoButtons();
            _updatingUi = false;
            _hasUnsavedScreenshotEdits = false;

            if (!string.IsNullOrEmpty(_currentScreenshotPath) && File.Exists(_currentScreenshotPath))
            {
                _needsRehydrateOnShow = true;
            }
            else
            {
                ResetScreenshotToInitialView();
                _needsRehydrateOnShow = false;
            }
        }
        else
        {
            string targetPath = _isTrimMode ? _originalVideoPath : _activePlaybackPath;
            _needsRehydrateOnShow = !string.IsNullOrEmpty(targetPath) && File.Exists(targetPath);
        }
    }

    private void ResetScreenshotToInitialView()
    {
        _isEditingExtractedFrame = false;
        _extractedFrameIndex = -1;
        _isShowingScreenshot = false;
        _currentScreenshotPath = "";
        _currentScreenshot = null;
        ScreenshotImage.Source = null;
        ScreenshotStageGrid.Visibility = Visibility.Collapsed;
        AnnotationToolbar.Visibility = Visibility.Collapsed;
        ExtractedFrameLeftPanel.Visibility = Visibility.Collapsed;
        PlaybackLeftToolsPanel.Visibility = Visibility.Visible;
        TrimBtnDivider.Visibility = Visibility.Collapsed;
        TrimButton.Visibility = Visibility.Collapsed;
        ExportFrameButton.Visibility = Visibility.Collapsed;
        InitialViewPanel.Visibility = Visibility.Visible;
        SaveButton.Visibility = Visibility.Collapsed;
        CopyButton.Visibility = Visibility.Collapsed;
        MenuShowCurrentFile.IsEnabled = false;
    }

    public void RehydrateOnShow()
    {
        CancelIdleMemoryTrim();
        if (!_needsRehydrateOnShow) return;
        _needsRehydrateOnShow = false;

        if (_isShowingScreenshot)
        {
            if (_currentScreenshot == null)
            {
                if (!string.IsNullOrEmpty(_currentScreenshotPath) && File.Exists(_currentScreenshotPath))
                {
                    try
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.UriSource = new Uri(_currentScreenshotPath, UriKind.Absolute);
                        bi.EndInit();
                        bi.Freeze();
                        LoadCapturedScreenshot(bi, isFreshCapture: false, existingPath: _currentScreenshotPath);
                    }
                    catch
                    {
                        ResetScreenshotToInitialView();
                    }
                }
                else
                {
                    ResetScreenshotToInitialView();
                }
            }
        }
        else
        {
            string targetPath = _isTrimMode ? _originalVideoPath : _activePlaybackPath;
            if (!string.IsNullOrEmpty(targetPath) && File.Exists(targetPath))
            {
                VideoInfo? preProbed = _isTrimMode
                    ? _originalVideoInfo
                    : (string.Equals(targetPath, _currentVideoPath, StringComparison.OrdinalIgnoreCase) ? _videoInfo : null);
                _ = LoadVideoIntoPlayerAsync(targetPath, preProbed: preProbed, initialFrame: _currentFrame, loadFilmstrip: _isTrimMode);
            }
        }
    }

    private async void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        if (!await ConfirmUnsavedChangesAsync()) return;
        DehydrateForTray();
        Hide();
        ScheduleIdleMemoryTrim();
    }

    public void DisposeResources()
    {
        CancelIdleMemoryTrim();
        CancelCaptureFrame();
        _toastTimer.Stop();
        CloseVideoPlayerInternal();
        CleanupProxyFile();
        ExitOcrMode();
        FramePreviewImage.Source = null;
        FilmstripGrid.Children.Clear();
        ScreenshotImage.Source = null;
        _currentScreenshot = null;
        try { _frameLoadCts?.Cancel(); _frameLoadCts?.Dispose(); } catch { }
        try { _filmstripCts?.Cancel(); _filmstripCts?.Dispose(); } catch { }
        try { _exportCts?.Cancel(); _exportCts?.Dispose(); } catch { }
        try { _nativeFrameCts?.Cancel(); _nativeFrameCts?.Dispose(); } catch { }
        try { _highSpeedFrameCts?.Cancel(); _highSpeedFrameCts?.Dispose(); } catch { }
        try { _proxyCts?.Cancel(); _proxyCts?.Dispose(); } catch { }
        try { _ocrCts?.Cancel(); _ocrCts?.Dispose(); } catch { }
        _frameCache.Dispose();
        SettingsService.CleanupOldTempRecordings(
            protectedPaths: [_currentVideoPath, _originalVideoPath, _activePlaybackPath]);
    }
}
