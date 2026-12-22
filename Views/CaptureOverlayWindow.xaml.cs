using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using SnippingToolPlus.Services;

namespace SnippingToolPlus.Views;

public enum ScreenshotCompletionAction
{
    Capture,  // Copy to clipboard + Auto-save (if enabled)
    SaveTo,   // Open SaveFileDialog directly
    CopyOnly  // Copy to clipboard only (no auto-save, no MainWindow)
}

public partial class CaptureOverlayWindow : Window
{
    private enum DragAction { None, DrawNew, Move, Resize, Freeform, SelectOcrText }
    private enum OverlaySubMode { Normal, TextExtractor, ColorPicker }
    private enum MarkupActionKind { AddStroke, EraseStroke, AddShape }
    private record MarkupHistoryItem(MarkupActionKind Kind, Stroke? Stroke, UIElement? Shape);
    private sealed record CaptureModeChoice(int Mode, string Icon, string Label);
    private sealed record OcrOverlayToken(int LineIndex, int WordIndex, string Text, Rect BoundsDip, Border Visual);

    private static readonly SolidColorBrush OcrBoxNormalBg = FreezeBrush(System.Windows.Media.Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush OcrBoxNormalBorder = FreezeBrush(System.Windows.Media.Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush OcrBoxHoverBg = FreezeBrush(System.Windows.Media.Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush OcrBoxHoverBorder = FreezeBrush(System.Windows.Media.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush OcrBoxSelectedBg = FreezeBrush(System.Windows.Media.Color.FromArgb(0x99, 0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush OcrBoxSelectedBorder = FreezeBrush(System.Windows.Media.Color.FromArgb(0xFF, 0x60, 0xCD, 0xFF));

    private static SolidColorBrush FreezeBrush(System.Windows.Media.Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static readonly CaptureModeChoice ModeChoiceRect = new(0, "\uF407", "矩形");
    private static readonly CaptureModeChoice ModeChoiceWindow = new(1, "\uE737", "視窗");
    private static readonly CaptureModeChoice ModeChoiceFull = new(2, "\uE9A6", "全螢幕");
    private static readonly CaptureModeChoice ModeChoiceFreeform = new(3, "\uF408", "任意形狀");
    private static readonly CaptureModeChoice[] ScreenshotModeChoices = [ModeChoiceRect, ModeChoiceWindow, ModeChoiceFull, ModeChoiceFreeform];
    private static readonly CaptureModeChoice[] RecordingModeChoices = [ModeChoiceRect, ModeChoiceWindow, ModeChoiceFull];

    private DragAction _dragAction = DragAction.None;
    private string _resizeTag = "";
    private System.Windows.Point _dragStartDip;
    private Rect _dragStartRect;
    private Rect _selectionDip = Rect.Empty;
    private readonly List<System.Windows.Point> _freeformDipPts = new();

    private bool _isRecordingMode;
    private bool _quickMarkupEnabled;
    private bool _inLiveMarkupStage;
    private int _captureMode; // 0=Rect, 1=Window, 2=Fullscreen, 3=Freeform
    private bool _countingDown;
    private bool _updatingUi;
    private bool _selectionFromWindow;
    private bool _hasDraggedRedraw;
    private bool _isReplayingHistory;
    private CancellationTokenSource? _countdownCts;

    // Text Extractor & Color Picker sub-modes
    private OverlaySubMode _subMode = OverlaySubMode.Normal;
    private CancellationTokenSource? _ocrCts;
    private bool _isOcrScanning;
    private OcrRecognitionResult? _ocrResult;
    private readonly List<OcrOverlayToken> _ocrTokens = new();
    private readonly HashSet<OcrOverlayToken> _selectedOcrTokens = new();
    private System.Windows.Point _ocrDragStartDip;
    private Storyboard? _ocrScanStoryboard;
    private string _colorPickerFormat = "HEX";
    private System.Windows.Media.Color _hoveredColor = Colors.White;
    private WriteableBitmap? _loupeBitmap;
    private readonly byte[] _loupePixels = new byte[11 * 11 * 4];
    private readonly byte[] _loupeRowBuf = new byte[11 * 4];
    private readonly SolidColorBrush _cpSwatchBrush = new(Colors.White);
    private bool _selectionVisualsDirty;
    private bool _colorPickerDirty;
    private System.Windows.Point _pendingColorDip;
    private int _lastBadgePhysW = -1;
    private int _lastBadgePhysH = -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmMargins
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref DwmMargins pMarInset);

    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    // Live Markup tool state
    private string _activeLmTool = "Pen"; // Pen, Highlighter, Eraser, Shapes
    private string _activeShapeKind = "Rect"; // Rect, Ellipse, Line, Arrow
    private System.Windows.Media.Color _penColor = System.Windows.Media.Color.FromRgb(0xFF, 0x3B, 0x30);
    private System.Windows.Media.Color _hiColor = System.Windows.Media.Color.FromRgb(0xFF, 0xD6, 0x0A);
    private double _penSize = 4.0;
    private double _hiSize = 18.0;
    private System.Windows.Media.Color _shapeFillColor = Colors.Transparent;
    private System.Windows.Media.Color _shapeStrokeColor = System.Windows.Media.Color.FromRgb(0xFF, 0x3B, 0x30);

    // Shape drawing state
    private bool _drawingShape;
    private System.Windows.Point _shapeStartPt;
    private FrameworkElement? _activeShapeElement;

    // Unified Undo / Redo history for Ink + Shapes
    private readonly Stack<MarkupHistoryItem> _undoStack = new();
    private readonly Stack<MarkupHistoryItem> _redoStack = new();

    private List<WindowSnapRect> _windows = new();
    private bool _windowsLoaded;
    private bool _windowsLoading;
    private bool _isClosed;
    private List<MonitorInfo> _monitors = new();
    private Bitmap? _frozenBitmap;
    private MonitorService.RECT _virtPhys;
    private double _dpiX = 1.0, _dpiY = 1.0;

    /// <summary>Set when user completes a Screenshot capture.</summary>
    public BitmapSource? CapturedScreenshot { get; private set; }
    public ScreenshotCompletionAction ScreenshotAction { get; private set; } = ScreenshotCompletionAction.Capture;
    public bool WasQuickMarkupCapture { get; private set; }

    /// <summary>Set when user confirms a Video Recording.</summary>
    public RecordingConfig? ResultConfig { get; private set; }
    public System.Windows.Point ToolbarScreenDipPos { get; private set; }

    /// <summary>Set when user copies extracted OCR text or a picked color directly from overlay.</summary>
    public string? ExtractedTextResult { get; private set; }
    public string? PickedColorResult { get; private set; }

    public CaptureOverlayWindow(Bitmap? preCapturedScreen = null, MonitorService.RECT? preCapturedBounds = null)
    {
        InitializeComponent();

        var s = SettingsService.Current;
        _isRecordingMode = s.IsRecordingMode;
        _quickMarkupEnabled = s.QuickMarkupEnabled;
        _captureMode = s.GetActiveCaptureMode(_isRecordingMode);

        if (preCapturedScreen != null && preCapturedBounds.HasValue)
        {
            _frozenBitmap = preCapturedScreen;
            _virtPhys = preCapturedBounds.Value;
            if (!_isRecordingMode)
                FrozenScreenImage.Source = ScreenshotService.ToBitmapSource(_frozenBitmap);
        }
        else if (_isRecordingMode)
        {
            // Recording mode does not display the frozen screenshot; defer GDI BitBlt unless user switches to screenshot/OCR/color-picker.
            _virtPhys = preCapturedBounds ?? MonitorService.GetVirtualScreenPhysicalBounds();
        }
        else
        {
            var (bmp, bounds) = ScreenshotService.CaptureVirtualScreen();
            _frozenBitmap = bmp;
            _virtPhys = bounds;
            FrozenScreenImage.Source = ScreenshotService.ToBitmapSource(_frozenBitmap);
        }

        QuickMarkupToggleBtn.IsChecked = _quickMarkupEnabled;
        MicToggle.IsChecked = s.IncludeMicrophoneByDefault;
        SysAudioToggle.IsChecked = s.IncludeSystemAudioByDefault;
        FpsBtnLabel.Text = $"{s.TargetFps} fps";
        UpdateAudioIcons();

        OverlayInkCanvas.Strokes.StrokesChanged += (_, args) =>
        {
            if (_isReplayingHistory) return;
            bool changed = false;
            foreach (var added in args.Added)
            {
                _undoStack.Push(new MarkupHistoryItem(MarkupActionKind.AddStroke, added, null));
                changed = true;
            }
            foreach (var removed in args.Removed)
            {
                _undoStack.Push(new MarkupHistoryItem(MarkupActionKind.EraseStroke, removed, null));
                changed = true;
            }
            if (changed)
            {
                _redoStack.Clear();
                UpdateUndoRedoButtons();
            }
        };

        SourceInitialized += (_, _) =>
        {
            WindowStyleHelper.MakeToolWindow(this);
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowStyleHelper.SetWindowPos(
                hwnd,
                WindowStyleHelper.HWND_TOPMOST,
                _virtPhys.Left,
                _virtPhys.Top,
                _virtPhys.Right - _virtPhys.Left,
                _virtPhys.Bottom - _virtPhys.Top,
                WindowStyleHelper.SWP_SHOWWINDOW);
        };

        SizeChanged += (_, _) => RefreshOverlayScale();

        Loaded += (_, _) =>
        {
            RefreshOverlayScale();

            _monitors = MonitorService.GetMonitors();
            if (_captureMode == 1)
                EnsureVisibleWindowsLoaded();

            ApplyLmTool("Pen");
            ApplyModeUi();
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
            CompositionTarget.Rendering += OnCompositionTargetRendering;
            Activate();
            Focus();
        };

        Closed += (_, _) =>
        {
            _isClosed = true;
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
            StopOcrScanningAnimation();
            try { _ocrCts?.Cancel(); _ocrCts?.Dispose(); } catch { }
            _ocrCts = null;
            try { _countdownCts?.Cancel(); _countdownCts?.Dispose(); } catch { }
            _countdownCts = null;
            ClearOcrOverlayResults();
            _isReplayingHistory = true;
            OverlayInkCanvas.Strokes.Clear();
            _isReplayingHistory = false;
            OverlayShapesCanvas.Children.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _freeformDipPts.Clear();
            _windows.Clear();
            _monitors.Clear();
            FrozenScreenImage.Source = null;
            CpLoupeImage.Source = null;
            _loupeBitmap = null;
            _frozenBitmap?.Dispose();
            _frozenBitmap = null;
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var source = HwndSource.FromHwnd(hwnd);
                if (source?.CompositionTarget != null)
                {
                    source.CompositionTarget.BackgroundColor = Colors.Transparent;
                }
                var margins = new DwmMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(hwnd, ref margins);
            }
        }
        catch { }
        base.OnSourceInitialized(e);
    }

    private void OnCompositionTargetRendering(object? sender, EventArgs e)
    {
        if (_selectionVisualsDirty)
        {
            _selectionVisualsDirty = false;
            UpdateSelectionVisuals();
        }
        if (_colorPickerDirty && _subMode == OverlaySubMode.ColorPicker)
        {
            _colorPickerDirty = false;
            UpdateColorPickerAtDip(_pendingColorDip);
        }
    }

    private void RefreshOverlayScale()
    {
        int physW = _virtPhys.Right - _virtPhys.Left;
        int physH = _virtPhys.Bottom - _virtPhys.Top;
        if (ActualWidth > 1 && ActualHeight > 1 && physW > 0 && physH > 0)
        {
            _dpiX = physW / ActualWidth;
            _dpiY = physH / ActualHeight;
        }
        else
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            _dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RefreshOverlayScale();
    }

    private void EnsureFrozenScreenCaptured()
    {
        if (_frozenBitmap != null)
        {
            FrozenScreenImage.Source ??= ScreenshotService.ToBitmapSource(_frozenBitmap);
            return;
        }

        // Started in Recording mode without a frozen frame: exclude overlay from capture without calling Hide()
        // (calling Hide() on a modal ShowDialog() window terminates the dialog loop and breaks DialogResult).
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        bool excludedByAffinity = false;
        bool hidRootOpacity = false;
        try
        {
            if (IsVisible && hwnd != IntPtr.Zero)
            {
                excludedByAffinity = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
                if (!excludedByAffinity)
                {
                    RootGrid.Opacity = 0;
                    hidRootOpacity = true;
                    Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                }
                try
                {
                    if (DwmFlush() != 0 || DwmFlush() != 0)
                        Thread.Sleep(32);
                }
                catch
                {
                    Thread.Sleep(32);
                }
            }

            var (bmp, bounds) = ScreenshotService.CaptureVirtualScreen();
            _frozenBitmap = bmp;
            _virtPhys = bounds;
            FrozenScreenImage.Source = ScreenshotService.ToBitmapSource(_frozenBitmap);
        }
        finally
        {
            if (excludedByAffinity && hwnd != IntPtr.Zero)
            {
                try { SetWindowDisplayAffinity(hwnd, WDA_NONE); } catch { }
            }
            if (hidRootOpacity)
            {
                RootGrid.Opacity = 1.0;
            }
        }
    }

    private void EnsureVisibleWindowsLoaded()
    {
        if (_windowsLoaded || _windowsLoading) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        _windowsLoading = true;
        _ = Task.Run(() => MonitorService.GetVisibleWindows(hwnd)).ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _windowsLoading = false;
                if (_isClosed) return;
                if (t.Status == TaskStatus.RanToCompletion && t.Result != null)
                {
                    _windows = t.Result;
                    _windowsLoaded = true;
                }
            });
        });
    }

    private void ApplyModeUi()
    {
        if (!_isRecordingMode)
            EnsureFrozenScreenCaptured();
        if (_captureMode == 1)
            EnsureVisibleWindowsLoaded();
        _updatingUi = true;

        ExitLiveMarkupStage(clearSelection: false);

        CameraActiveBg.Visibility = _isRecordingMode ? Visibility.Collapsed : Visibility.Visible;
        CameraIndicator.Visibility = _isRecordingMode ? Visibility.Collapsed : Visibility.Visible;
        VideoActiveBg.Visibility = _isRecordingMode ? Visibility.Visible : Visibility.Collapsed;
        VideoIndicator.Visibility = _isRecordingMode ? Visibility.Visible : Visibility.Collapsed;

        FrozenScreenImage.Visibility = _isRecordingMode ? Visibility.Collapsed : Visibility.Visible;
        ScreenshotExtraControls.Visibility = _isRecordingMode ? Visibility.Collapsed : Visibility.Visible;
        RecordingExtraControls.Visibility = _isRecordingMode ? Visibility.Visible : Visibility.Collapsed;

        if (_isRecordingMode && _captureMode == 3) _captureMode = 0;

        var modeChoices = _isRecordingMode ? RecordingModeChoices : ScreenshotModeChoices;
        if (!ReferenceEquals(OverlayModeComboBox.ItemsSource, modeChoices))
            OverlayModeComboBox.ItemsSource = modeChoices;
        OverlayModeComboBox.SelectedItem = modeChoices.FirstOrDefault(m => m.Mode == _captureMode) ?? ModeChoiceRect;

        QuickMarkupToggleBtn.IsChecked = _quickMarkupEnabled;
        _updatingUi = false;

        WindowHoverBorder.Visibility = Visibility.Collapsed;
        FreeformPolyline.Visibility = Visibility.Collapsed;
        _freeformDipPts.Clear();
        _selectionFromWindow = false;

        if (!_isRecordingMode)
        {
            _selectionDip = Rect.Empty;
            HelperTextBlock.Text = _captureMode switch
            {
                1 => _quickMarkupEnabled ? "按一下視窗進入快速標記" : "按一下視窗以立即截圖",
                2 => _quickMarkupEnabled ? "按一下螢幕進入快速標記" : "按一下螢幕以截取全螢幕（或按 Enter 截取主螢幕）",
                3 => "按住滑鼠左鍵自由圈選截圖範圍",
                _ => _quickMarkupEnabled ? "拖曳選取範圍以開始快速標記" : "拖曳以選取截圖範圍"
            };
        }
        else
        {
            HelperTextBlock.Text = _captureMode switch
            {
                1 => "按一下視窗以選取錄製區域",
                2 => "按一下螢幕以選取全螢幕錄製（或直接按「開始」）",
                _ => "拖曳以選取錄製區域"
            };

            if (_captureMode == 2)
                SelectMonitorRect(_monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault());
            else
                _selectionDip = Rect.Empty;
        }

        PositionToolbarOnPrimaryMonitor();
        UpdateSelectionVisuals();
    }

    private void EnterLiveMarkupStage(Rect rectDip)
    {
        _selectionDip = rectDip;
        _inLiveMarkupStage = true;
        WindowHoverBorder.Visibility = Visibility.Collapsed;
        HelperTextBlock.Visibility = Visibility.Collapsed;

        _isReplayingHistory = true;
        OverlayInkCanvas.Strokes.Clear();
        _isReplayingHistory = false;
        OverlayShapesCanvas.Children.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        UpdateUndoRedoButtons();

        LiveMarkupRegion.Visibility = Visibility.Visible;
        LiveMarkupToolbarRoot.Visibility = Visibility.Visible;

        SelectionBorder.StrokeDashArray = new DoubleCollection { 5, 4 };
        SelectionBorder.StrokeThickness = 2;

        ApplyLmTool(_activeLmTool);
        UpdateSelectionVisuals();
        PositionLiveMarkupToolbar();
    }

    private void ExitLiveMarkupStage(bool clearSelection)
    {
        _inLiveMarkupStage = false;
        LiveMarkupRegion.Visibility = Visibility.Collapsed;
        LiveMarkupToolbarRoot.Visibility = Visibility.Collapsed;
        _isReplayingHistory = true;
        OverlayInkCanvas.Strokes.Clear();
        _isReplayingHistory = false;
        OverlayShapesCanvas.Children.Clear();
        _undoStack.Clear();
        _redoStack.Clear();

        SelectionBorder.StrokeDashArray = null;
        SelectionBorder.StrokeThickness = 1.5;

        if (clearSelection)
        {
            _selectionDip = Rect.Empty;
            UpdateSelectionVisuals();
        }
    }

    private void PositionLiveMarkupToolbar()
    {
        if (!_inLiveMarkupStage || _selectionDip.IsEmpty) return;

        double barW = LiveMarkupToolbarRoot.ActualWidth;
        double barH = LiveMarkupToolbarRoot.ActualHeight;
        if (barW < 1 || barH < 1)
        {
            LiveMarkupToolbarRoot.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            barW = LiveMarkupToolbarRoot.DesiredSize.Width;
            barH = LiveMarkupToolbarRoot.DesiredSize.Height;
        }

        var mon = FindMonitorAtDip(new System.Windows.Point(_selectionDip.Left + _selectionDip.Width / 2, _selectionDip.Top + _selectionDip.Height / 2));
        double monLeft = mon != null ? (mon.Left - _virtPhys.Left) / _dpiX : 0;
        double monTop = mon != null ? (mon.Top - _virtPhys.Top) / _dpiY : 0;
        double monRight = mon != null ? monLeft + (mon.Width / _dpiX) : ActualWidth;
        double monBottom = mon != null ? monTop + (mon.Height / _dpiY) : ActualHeight;

        double left = _selectionDip.Left + (_selectionDip.Width - barW) / 2.0;
        left = Math.Clamp(left, monLeft + 10, Math.Max(monLeft + 10, monRight - barW - 10));

        // Prefer right below selection box (exact match to native screenshot); flip above if near bottom
        double top = _selectionDip.Bottom + 12;
        if (top + barH > monBottom - 10)
        {
            top = _selectionDip.Top - barH - 12;
        }
        if (top < monTop + 68)
        {
            top = Math.Min(monBottom - barH - 10, _selectionDip.Bottom - barH - 12);
        }

        Canvas.SetLeft(LiveMarkupToolbarRoot, left);
        Canvas.SetTop(LiveMarkupToolbarRoot, top);
    }

    private void SelectMonitorRect(MonitorInfo? mon)
    {
        if (mon == null)
        {
            double pl = (0 - _virtPhys.Left) / _dpiX;
            double pt = (0 - _virtPhys.Top) / _dpiY;
            _selectionDip = new Rect(pl, pt, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        }
        else
        {
            _selectionDip = new Rect(
                (mon.Left - _virtPhys.Left) / _dpiX,
                (mon.Top - _virtPhys.Top) / _dpiY,
                mon.Width / _dpiX,
                mon.Height / _dpiY);
        }
    }

    private void PositionToolbarOnPrimaryMonitor()
    {
        var prim = _monitors.FirstOrDefault(m => m.IsPrimary);
        double primLeftDip = prim != null ? (prim.Left - _virtPhys.Left) / _dpiX : (0 - _virtPhys.Left) / _dpiX;
        double primTopDip = prim != null ? (prim.Top - _virtPhys.Top) / _dpiY : (0 - _virtPhys.Top) / _dpiY;
        double primWidthDip = prim != null ? prim.Width / _dpiX : SystemParameters.PrimaryScreenWidth;

        FloatingToolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double tbW = FloatingToolbar.DesiredSize.Width;
        double tbLeft = primLeftDip + (primWidthDip - tbW) / 2.0;
        double tbTop = primTopDip + 16;

        Canvas.SetLeft(FloatingToolbar, tbLeft);
        Canvas.SetTop(FloatingToolbar, tbTop);

        HelperTextBlock.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(HelperTextBlock, primLeftDip + (primWidthDip - HelperTextBlock.DesiredSize.Width) / 2.0);
        Canvas.SetTop(HelperTextBlock, tbTop + FloatingToolbar.DesiredSize.Height + 18);

        // Store top-center coordinate in screen DIPs so RecordingBarWindow morphs centered in-place
        ToolbarScreenDipPos = new System.Windows.Point((_virtPhys.Left / _dpiX) + tbLeft + tbW / 2.0, (_virtPhys.Top / _dpiY) + tbTop);
    }

    private void UpdateAudioIcons()
    {
        MicIcon.Text = MicToggle.IsChecked == true ? "\uE720" : "\uF781";
        MicToggle.ToolTip = MicToggle.IsChecked == true ? "關閉麥克風" : "開啟麥克風";
        SysAudioIcon.Text = SysAudioToggle.IsChecked == true ? "\uE767" : "\uE74F";
        SysAudioToggle.ToolTip = SysAudioToggle.IsChecked == true ? "靜音系統音訊" : "開啟系統音訊";
    }

    private void UpdateSelectionVisuals()
    {
        _selectionVisualsDirty = false;
        double fullW = Math.Max(0, ActualWidth);
        double fullH = Math.Max(0, ActualHeight);

        if (_selectionDip.IsEmpty || _selectionDip.Width < 8 || _selectionDip.Height < 8)
        {
            Canvas.SetLeft(DimTop, 0);
            Canvas.SetTop(DimTop, 0);
            DimTop.Width = fullW;
            DimTop.Height = fullH;
            DimTop.Visibility = Visibility.Visible;
            DimBottom.Visibility = Visibility.Collapsed;
            DimLeft.Visibility = Visibility.Collapsed;
            DimRight.Visibility = Visibility.Collapsed;

            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            HelperTextBlock.Visibility = (_countingDown || _dragAction == DragAction.Freeform) ? Visibility.Collapsed : Visibility.Visible;
            StartRecBtn.IsEnabled = false;
            return;
        }

        HelperTextBlock.Visibility = Visibility.Collapsed;

        double selL = Math.Clamp(_selectionDip.Left, 0, fullW);
        double selT = Math.Clamp(_selectionDip.Top, 0, fullH);
        double selR = Math.Clamp(_selectionDip.Right, selL, fullW);
        double selB = Math.Clamp(_selectionDip.Bottom, selT, fullH);
        double selH = selB - selT;

        Canvas.SetLeft(DimTop, 0);
        Canvas.SetTop(DimTop, 0);
        DimTop.Width = fullW;
        DimTop.Height = selT;
        DimTop.Visibility = selT > 0 ? Visibility.Visible : Visibility.Collapsed;

        Canvas.SetLeft(DimBottom, 0);
        Canvas.SetTop(DimBottom, selB);
        DimBottom.Width = fullW;
        DimBottom.Height = Math.Max(0, fullH - selB);
        DimBottom.Visibility = fullH - selB > 0 ? Visibility.Visible : Visibility.Collapsed;

        Canvas.SetLeft(DimLeft, 0);
        Canvas.SetTop(DimLeft, selT);
        DimLeft.Width = selL;
        DimLeft.Height = selH;
        DimLeft.Visibility = (selL > 0 && selH > 0) ? Visibility.Visible : Visibility.Collapsed;

        Canvas.SetLeft(DimRight, selR);
        Canvas.SetTop(DimRight, selT);
        DimRight.Width = Math.Max(0, fullW - selR);
        DimRight.Height = selH;
        DimRight.Visibility = (fullW - selR > 0 && selH > 0) ? Visibility.Visible : Visibility.Collapsed;

        SelectionBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBorder, _selectionDip.Left);
        Canvas.SetTop(SelectionBorder, _selectionDip.Top);
        SelectionBorder.Width = _selectionDip.Width;
        SelectionBorder.Height = _selectionDip.Height;

        if (_inLiveMarkupStage)
        {
            Canvas.SetLeft(LiveMarkupRegion, _selectionDip.Left);
            Canvas.SetTop(LiveMarkupRegion, _selectionDip.Top);
            LiveMarkupRegion.Width = _selectionDip.Width;
            LiveMarkupRegion.Height = _selectionDip.Height;
            OverlayInkCanvas.Width = _selectionDip.Width;
            OverlayInkCanvas.Height = _selectionDip.Height;
            OverlayShapesCanvas.Width = _selectionDip.Width;
            OverlayShapesCanvas.Height = _selectionDip.Height;
        }

        int physW = Math.Max(1, (int)Math.Round(_selectionDip.Width * _dpiX));
        int physH = Math.Max(1, (int)Math.Round(_selectionDip.Height * _dpiY));
        if (physW != _lastBadgePhysW || physH != _lastBadgePhysH)
        {
            _lastBadgePhysW = physW;
            _lastBadgePhysH = physH;
            SizeBadgeText.Text = $"{physW} × {physH}";
        }
        SizeBadge.Visibility = _inLiveMarkupStage ? Visibility.Collapsed : Visibility.Visible;
        double badgeTop = _selectionDip.Top - 28;
        if (badgeTop < 4) badgeTop = _selectionDip.Bottom + 6;
        Canvas.SetLeft(SizeBadge, _selectionDip.Left);
        Canvas.SetTop(SizeBadge, badgeTop);

        if (_isRecordingMode || _inLiveMarkupStage)
        {
            PlaceHandle(H_TL, _selectionDip.Left, _selectionDip.Top);
            PlaceHandle(H_TC, _selectionDip.Left + _selectionDip.Width / 2, _selectionDip.Top);
            PlaceHandle(H_TR, _selectionDip.Right, _selectionDip.Top);
            PlaceHandle(H_ML, _selectionDip.Left, _selectionDip.Top + _selectionDip.Height / 2);
            PlaceHandle(H_MR, _selectionDip.Right, _selectionDip.Top + _selectionDip.Height / 2);
            PlaceHandle(H_BL, _selectionDip.Left, _selectionDip.Bottom);
            PlaceHandle(H_BC, _selectionDip.Left + _selectionDip.Width / 2, _selectionDip.Bottom);
            PlaceHandle(H_BR, _selectionDip.Right, _selectionDip.Bottom);
            SetHandlesVisibility(Visibility.Visible);
        }
        else
        {
            SetHandlesVisibility(Visibility.Collapsed);
        }

        if (_inLiveMarkupStage) PositionLiveMarkupToolbar();

        StartRecBtn.IsEnabled = _isRecordingMode && !_countingDown && _selectionDip.Width >= 16 && _selectionDip.Height >= 16;
    }

    private void PlaceHandle(FrameworkElement el, double cx, double cy)
    {
        Canvas.SetLeft(el, cx - el.Width / 2);
        Canvas.SetTop(el, cy - el.Height / 2);
    }

    private void SetHandlesVisibility(Visibility vis)
    {
        H_TL.Visibility = H_TC.Visibility = H_TR.Visibility =
        H_ML.Visibility = H_MR.Visibility =
        H_BL.Visibility = H_BC.Visibility = H_BR.Visibility = vis;
    }

    // ==================== MOUSE INTERACTIONS ====================

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_countingDown) return;
        if (IsDescendantOf(e.OriginalSource as DependencyObject, FloatingToolbar)) return;
        if (IsDescendantOf(e.OriginalSource as DependencyObject, LiveMarkupToolbarRoot)) return;
        if (IsDescendantOf(e.OriginalSource as DependencyObject, TextExtractorToolbar)) return;
        if (IsDescendantOf(e.OriginalSource as DependencyObject, ColorPickerToolbar)) return;
        if (IsDescendantOf(e.OriginalSource as DependencyObject, OcrSelectionCopyPill)) return;

        var pos = e.GetPosition(RootGrid);

        if (_subMode == OverlaySubMode.ColorPicker)
        {
            UpdateColorPickerAtDip(pos);
            string formatted = FormatColor(_hoveredColor, _colorPickerFormat);
            ClipboardService.TrySetText(formatted);
            PickedColorResult = formatted;
            DialogResult = true;
            return;
        }

        if (_subMode == OverlaySubMode.TextExtractor)
        {
            if (_isOcrScanning) return;

            if (_ocrTokens.Count > 0 && !_selectionDip.IsEmpty && _selectionDip.Contains(pos))
            {
                _dragAction = DragAction.SelectOcrText;
                _ocrDragStartDip = pos;
                OcrSelectionCopyPill.Visibility = Visibility.Collapsed;
                OcrDragMarquee.Visibility = Visibility.Collapsed;
                RootGrid.CaptureMouse();
                e.Handled = true;
                return;
            }

            // Start dragging a new OCR region
            ClearOcrOverlayResults();
            _dragAction = DragAction.DrawNew;
            _dragStartDip = pos;
            _selectionDip = new Rect(pos, new System.Windows.Size(0, 0));
            UpdateSelectionVisuals();
            RootGrid.CaptureMouse();
            e.Handled = true;
            return;
        }

        // Allow resize handles during BOTH Recording and Live Markup
        if ((_isRecordingMode || _inLiveMarkupStage) && e.OriginalSource is FrameworkElement fe && fe.Tag is string tag &&
            tag is "TL" or "TC" or "TR" or "ML" or "MR" or "BL" or "BC" or "BR")
        {
            _dragAction = DragAction.Resize;
            _selectionFromWindow = false;
            _resizeTag = tag;
            _dragStartDip = pos;
            _dragStartRect = _selectionDip;
            RootGrid.CaptureMouse();
            e.Handled = true;
            return;
        }

        // In Live Markup stage, clicks inside LiveMarkupRegion belong to InkCanvas / ShapesCanvas!
        if (_inLiveMarkupStage)
        {
            if (IsDescendantOf(e.OriginalSource as DependencyObject, LiveMarkupRegion))
                return;
            // Clicking outside while in Live Markup does nothing destructive (user uses 🗑 or Esc)
            return;
        }

        // Fullscreen mode click
        if (_captureMode == 2)
        {
            var mon = FindMonitorAtDip(pos);
            SelectMonitorRect(mon);
            if (!_isRecordingMode)
            {
                if (_quickMarkupEnabled) EnterLiveMarkupStage(_selectionDip);
                else FinishScreenshotRect(_selectionDip, ScreenshotCompletionAction.Capture);
            }
            else
            {
                WindowHoverBorder.Visibility = Visibility.Collapsed;
                UpdateSelectionVisuals();
            }
            return;
        }

        // Window mode click
        if (_captureMode == 1)
        {
            var hit = FindWindowAtDip(pos);
            if (hit != null)
            {
                _selectionDip = ClampRect(new Rect(
                    (hit.Left - _virtPhys.Left) / _dpiX,
                    (hit.Top - _virtPhys.Top) / _dpiY,
                    hit.Width / _dpiX,
                    hit.Height / _dpiY));
                WindowHoverBorder.Visibility = Visibility.Collapsed;
                if (!_isRecordingMode)
                {
                    if (_quickMarkupEnabled) EnterLiveMarkupStage(_selectionDip);
                    else FinishScreenshotRect(_selectionDip, ScreenshotCompletionAction.Capture);
                }
                else
                {
                    _captureMode = 0;
                    _selectionFromWindow = true;
                    _updatingUi = true;
                    OverlayModeComboBox.SelectedItem = ModeChoiceRect;
                    _updatingUi = false;
                    RootGrid.Cursor = Cursors.Cross;
                    UpdateSelectionVisuals();
                }
            }
            return;
        }

        // Freeform mode (Screenshot only)
        if (!_isRecordingMode && _captureMode == 3)
        {
            _dragAction = DragAction.Freeform;
            _freeformDipPts.Clear();
            _freeformDipPts.Add(pos);
            FreeformPolyline.Points = new PointCollection { pos };
            FreeformPolyline.Visibility = Visibility.Visible;
            HelperTextBlock.Visibility = Visibility.Collapsed;
            RootGrid.CaptureMouse();
            return;
        }

        // Recording mode move inside custom rectangle selection (when selection came from Window mode, dragging inside redraws a rectangle instead!)
        if (_isRecordingMode && !_selectionFromWindow && !_selectionDip.IsEmpty && _selectionDip.Contains(pos))
        {
            _dragAction = DragAction.Move;
            _dragStartDip = pos;
            _dragStartRect = _selectionDip;
            RootGrid.CaptureMouse();
            e.Handled = true;
            return;
        }

        // Draw new selection rectangle (if redrawing from a window selection, preserve window rect until user actually drags)
        _dragAction = DragAction.DrawNew;
        _dragStartDip = pos;
        _dragStartRect = _selectionDip;
        _hasDraggedRedraw = false;
        if (!_selectionFromWindow)
        {
            _selectionDip = new Rect(pos, new System.Windows.Size(0, 0));
            UpdateSelectionVisuals();
        }
        RootGrid.CaptureMouse();
    }

    private void RootGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (_countingDown) return;
        var pos = e.GetPosition(RootGrid);

        if (_subMode == OverlaySubMode.ColorPicker)
        {
            bool overToolbar = IsDescendantOf(e.OriginalSource as DependencyObject, ColorPickerToolbar);
            if (overToolbar)
            {
                RootGrid.Cursor = Cursors.Arrow;
                ColorPickerLoupe.Visibility = Visibility.Collapsed;
                _colorPickerDirty = false;
                return;
            }
            RootGrid.Cursor = Cursors.Cross;
            ColorPickerLoupe.Visibility = Visibility.Visible;
            _pendingColorDip = pos;
            _colorPickerDirty = true;
            return;
        }

        if (_subMode == OverlaySubMode.TextExtractor)
        {
            if (_dragAction == DragAction.SelectOcrText)
            {
                double x = Math.Min(_ocrDragStartDip.X, pos.X);
                double y = Math.Min(_ocrDragStartDip.Y, pos.Y);
                double w = Math.Abs(pos.X - _ocrDragStartDip.X);
                double h = Math.Abs(pos.Y - _ocrDragStartDip.Y);
                var dragRect = new Rect(x, y, Math.Max(1, w), Math.Max(1, h));

                if (w >= 4 || h >= 4)
                {
                    OcrDragMarquee.Visibility = Visibility.Visible;
                    Canvas.SetLeft(OcrDragMarquee, x);
                    Canvas.SetTop(OcrDragMarquee, y);
                    OcrDragMarquee.Width = w;
                    OcrDragMarquee.Height = h;
                    UpdateOcrDragSelection(dragRect);
                }
                return;
            }

            if (_dragAction == DragAction.None)
            {
                RootGrid.Cursor = (_ocrTokens.Count > 0 && !_selectionDip.IsEmpty && _selectionDip.Contains(pos))
                    ? Cursors.IBeam
                    : Cursors.Cross;
                return;
            }
        }

        if (_inLiveMarkupStage && _dragAction == DragAction.None)
        {
            RootGrid.Cursor = Cursors.Arrow;
            return;
        }

        if (_captureMode == 1 && _dragAction == DragAction.None)
        {
            var hit = FindWindowAtDip(pos);
            if (hit != null)
            {
                var clampedHover = ClampRect(new Rect(
                    (hit.Left - _virtPhys.Left) / _dpiX,
                    (hit.Top - _virtPhys.Top) / _dpiY,
                    hit.Width / _dpiX,
                    hit.Height / _dpiY));
                WindowHoverBorder.Visibility = Visibility.Visible;
                WindowHoverBorder.Margin = new Thickness(clampedHover.Left, clampedHover.Top, 0, 0);
                WindowHoverBorder.Width = clampedHover.Width;
                WindowHoverBorder.Height = clampedHover.Height;
            }
            else WindowHoverBorder.Visibility = Visibility.Collapsed;
            RootGrid.Cursor = Cursors.Hand;
            return;
        }

        if (_captureMode == 2 && _dragAction == DragAction.None && !_isRecordingMode)
        {
            var mon = FindMonitorAtDip(pos);
            if (mon != null)
            {
                WindowHoverBorder.Visibility = Visibility.Visible;
                WindowHoverBorder.Margin = new Thickness((mon.Left - _virtPhys.Left) / _dpiX, (mon.Top - _virtPhys.Top) / _dpiY, 0, 0);
                WindowHoverBorder.Width = mon.Width / _dpiX;
                WindowHoverBorder.Height = mon.Height / _dpiY;
            }
            RootGrid.Cursor = Cursors.Hand;
            return;
        }

        if (_dragAction == DragAction.Freeform)
        {
            _freeformDipPts.Add(pos);
            FreeformPolyline.Points.Add(pos);
            return;
        }

        if (_dragAction == DragAction.None)
        {
            RootGrid.Cursor = (_isRecordingMode && !_selectionFromWindow && !_selectionDip.IsEmpty && _selectionDip.Contains(pos))
                ? Cursors.SizeAll
                : Cursors.Cross;
            return;
        }

        double dx = pos.X - _dragStartDip.X;
        double dy = pos.Y - _dragStartDip.Y;

        if (_dragAction == DragAction.DrawNew)
        {
            if (_selectionFromWindow && !_hasDraggedRedraw)
            {
                if (Math.Abs(dx) < 4 && Math.Abs(dy) < 4) return;
                _hasDraggedRedraw = true;
                _selectionFromWindow = false;
            }
            double x = Math.Min(_dragStartDip.X, pos.X);
            double y = Math.Min(_dragStartDip.Y, pos.Y);
            double w = Math.Abs(pos.X - _dragStartDip.X);
            double h = Math.Abs(pos.Y - _dragStartDip.Y);
            _selectionDip = ClampRect(new Rect(x, y, w, h));
        }
        else if (_dragAction == DragAction.Move)
        {
            double nx = Math.Clamp(_dragStartRect.Left + dx, 0, Math.Max(0, ActualWidth - _dragStartRect.Width));
            double ny = Math.Clamp(_dragStartRect.Top + dy, 0, Math.Max(0, ActualHeight - _dragStartRect.Height));
            _selectionDip = new Rect(nx, ny, _dragStartRect.Width, _dragStartRect.Height);
        }
        else if (_dragAction == DragAction.Resize)
        {
            double l = _dragStartRect.Left, t = _dragStartRect.Top;
            double r = _dragStartRect.Right, b = _dragStartRect.Bottom;
            if (_resizeTag.Contains('L')) l = Math.Min(r - 32, l + dx);
            if (_resizeTag.Contains('R')) r = Math.Max(l + 32, r + dx);
            if (_resizeTag.Contains('T')) t = Math.Min(b - 32, t + dy);
            if (_resizeTag.Contains('B')) b = Math.Max(t + 32, b + dy);
            _selectionDip = ClampRect(new Rect(l, t, Math.Max(32, r - l), Math.Max(32, b - t)));
        }

        _selectionVisualsDirty = true;
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragAction == DragAction.None) return;

        var action = _dragAction;
        _dragAction = DragAction.None;
        RootGrid.ReleaseMouseCapture();

        if (_subMode == OverlaySubMode.TextExtractor)
        {
            if (action == DragAction.SelectOcrText)
            {
                var upPos = e.GetPosition(RootGrid);
                OcrDragMarquee.Visibility = Visibility.Collapsed;
                double dist = double.Hypot(upPos.X - _ocrDragStartDip.X, upPos.Y - _ocrDragStartDip.Y);
                if (dist < 4.0)
                {
                    SelectSingleOcrTokenAt(upPos);
                }
                PositionOcrSelectionCopyPill();
                return;
            }

            if (action == DragAction.DrawNew && _selectionDip.Width >= 8 && _selectionDip.Height >= 8)
            {
                _ = RunOverlayOcrForRegionAsync(_selectionDip, forceCopyAllAndClose: false);
                return;
            }

            _selectionDip = Rect.Empty;
            UpdateSelectionVisuals();
            return;
        }

        if (!_isRecordingMode && !_inLiveMarkupStage)
        {
            if (action == DragAction.DrawNew && _selectionDip.Width >= 8 && _selectionDip.Height >= 8)
            {
                if (_quickMarkupEnabled)
                {
                    EnterLiveMarkupStage(_selectionDip);
                }
                else
                {
                    FinishScreenshotRect(_selectionDip, ScreenshotCompletionAction.Capture);
                }
                return;
            }
            if (action == DragAction.Freeform && _freeformDipPts.Count >= 5)
            {
                FinishScreenshotFreeform();
                return;
            }
            FreeformPolyline.Visibility = Visibility.Collapsed;
            _selectionDip = Rect.Empty;
        }

        UpdateSelectionVisuals();
    }

    // ==================== LIVE MARKUP TOOLS (Pen / Highlighter / Eraser / Shapes) ====================

    private void ApplyLmTool(string tool)
    {
        _activeLmTool = tool;
        LmPenBtn.IsChecked = tool == "Pen";
        LmHighlighterBtn.IsChecked = tool == "Highlighter";
        LmEraserBtn.IsChecked = tool == "Eraser";
        LmShapesBtn.IsChecked = tool == "Shapes";

        LmInkSubBar.Visibility = (tool is "Pen" or "Highlighter") ? Visibility.Visible : Visibility.Collapsed;
        LmShapesSubBar.Visibility = tool == "Shapes" ? Visibility.Visible : Visibility.Collapsed;

        if (tool == "Shapes")
        {
            OverlayInkCanvas.EditingMode = InkCanvasEditingMode.None;
            OverlayShapesCanvas.IsHitTestVisible = true;
            OverlayShapesCanvas.Cursor = Cursors.Cross;
        }
        else if (tool == "Eraser")
        {
            OverlayShapesCanvas.IsHitTestVisible = false;
            OverlayInkCanvas.EditingMode = InkCanvasEditingMode.EraseByStroke;
        }
        else
        {
            OverlayShapesCanvas.IsHitTestVisible = false;
            OverlayInkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            bool isHi = tool == "Highlighter";
            _updatingUi = true;
            LmStrokeSizeSlider.Value = isHi ? _hiSize : _penSize;
            _updatingUi = false;

            OverlayInkCanvas.DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = isHi ? _hiColor : _penColor,
                FitToCurve = true,
                IsHighlighter = isHi,
                Width = isHi ? _hiSize : _penSize,
                Height = isHi ? _hiSize : _penSize,
                StylusTip = isHi ? StylusTip.Rectangle : StylusTip.Ellipse
            };
            UpdateLmSwatchHighlight(isHi ? _hiColor : _penColor);
        }

        if (_inLiveMarkupStage) PositionLiveMarkupToolbar();
    }

    private void UpdateLmSwatchHighlight(System.Windows.Media.Color activeColor)
    {
        var accentBrush = (System.Windows.Media.Brush)FindResource("AccentBrush");
        foreach (var child in LmInkSwatchPanel.Children)
        {
            if (child is Button btn && btn.Tag is string hex)
            {
                var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
                bool selected = c == activeColor;
                btn.BorderBrush = selected ? accentBrush : System.Windows.Media.Brushes.Transparent;
                btn.Background = selected ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)) : System.Windows.Media.Brushes.Transparent;
            }
        }
    }

    private void LmToolBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ToggleButton tb && tb.Tag is string tool)
            ApplyLmTool(tool);
    }

    private void LmInkColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string hex)
        {
            var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            if (_activeLmTool == "Highlighter")
            {
                _hiColor = c;
                LmHiColorDot.Background = new SolidColorBrush(c);
            }
            else
            {
                _penColor = c;
                LmPenColorDot.Background = new SolidColorBrush(c);
            }
            ApplyLmTool(_activeLmTool);
        }
    }

    private void LmStrokeSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _updatingUi || OverlayInkCanvas == null || LmShapesSubBar == null) return;
        if (_activeLmTool == "Highlighter") _hiSize = e.NewValue;
        else _penSize = e.NewValue;
        ApplyLmTool(_activeLmTool);
    }

    private void ShapeKind_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ToggleButton tb && tb.Tag is string kind)
        {
            _activeShapeKind = kind;
            ShapeRectBtn.IsChecked = kind == "Rect";
            ShapeEllipseBtn.IsChecked = kind == "Ellipse";
            ShapeLineBtn.IsChecked = kind == "Line";
            ShapeArrowBtn.IsChecked = kind == "Arrow";
        }
    }

    private void ShapeFillBtn_Click(object sender, RoutedEventArgs e)
    {
        ShapeFillMenu.PlacementTarget = ShapeFillBtn;
        ShapeFillMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ShapeFillMenu.IsOpen = true;
    }

    private void ShapeFillColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string hex)
        {
            _shapeFillColor = hex == "Transparent"
                ? Colors.Transparent
                : (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            ShapeFillSwatch.Fill = new SolidColorBrush(_shapeFillColor);
        }
    }

    private void ShapeStrokeBtn_Click(object sender, RoutedEventArgs e)
    {
        ShapeStrokeMenu.PlacementTarget = ShapeStrokeBtn;
        ShapeStrokeMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ShapeStrokeMenu.IsOpen = true;
    }

    private void ShapeStrokeColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string hex)
        {
            _shapeStrokeColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            ShapeStrokeSwatch.Fill = new SolidColorBrush(_shapeStrokeColor);
        }
    }

    private void ShapesCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_activeLmTool != "Shapes") return;
        _drawingShape = true;
        _shapeStartPt = e.GetPosition(OverlayShapesCanvas);

        var strokeBrush = new SolidColorBrush(_shapeStrokeColor);
        var fillBrush = new SolidColorBrush(_shapeFillColor);

        _activeShapeElement = _activeShapeKind switch
        {
            "Ellipse" => new Ellipse { Stroke = strokeBrush, Fill = fillBrush, StrokeThickness = 3 },
            "Line" => new Line { Stroke = strokeBrush, StrokeThickness = 3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, X1 = _shapeStartPt.X, Y1 = _shapeStartPt.Y, X2 = _shapeStartPt.X, Y2 = _shapeStartPt.Y },
            "Arrow" => new Path { Stroke = strokeBrush, Fill = strokeBrush, StrokeThickness = 3, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round },
            _ => new System.Windows.Shapes.Rectangle { Stroke = strokeBrush, Fill = fillBrush, StrokeThickness = 3, RadiusX = 2, RadiusY = 2 }
        };

        OverlayShapesCanvas.Children.Add(_activeShapeElement);
        OverlayShapesCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void ShapesCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_drawingShape || _activeShapeElement == null) return;
        var p = e.GetPosition(OverlayShapesCanvas);

        if (_activeShapeElement is System.Windows.Shapes.Rectangle or Ellipse)
        {
            double x = Math.Min(_shapeStartPt.X, p.X);
            double y = Math.Min(_shapeStartPt.Y, p.Y);
            double w = Math.Max(2, Math.Abs(p.X - _shapeStartPt.X));
            double h = Math.Max(2, Math.Abs(p.Y - _shapeStartPt.Y));
            Canvas.SetLeft(_activeShapeElement, x);
            Canvas.SetTop(_activeShapeElement, y);
            _activeShapeElement.Width = w;
            _activeShapeElement.Height = h;
        }
        else if (_activeShapeElement is Line line)
        {
            line.X2 = p.X;
            line.Y2 = p.Y;
        }
        else if (_activeShapeElement is Path arrowPath)
        {
            arrowPath.Data = BuildArrowGeometry(_shapeStartPt, p);
        }
    }

    private void ShapesCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_drawingShape) return;
        _drawingShape = false;
        OverlayShapesCanvas.ReleaseMouseCapture();

        if (_activeShapeElement != null)
        {
            var endPt = e.GetPosition(OverlayShapesCanvas);
            double dx = endPt.X - _shapeStartPt.X, dy = endPt.Y - _shapeStartPt.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < 3.0)
            {
                OverlayShapesCanvas.Children.Remove(_activeShapeElement);
            }
            else
            {
                _undoStack.Push(new MarkupHistoryItem(MarkupActionKind.AddShape, null, _activeShapeElement));
                _redoStack.Clear();
                UpdateUndoRedoButtons();
            }
            _activeShapeElement = null;
        }
        e.Handled = true;
    }

    private static Geometry BuildArrowGeometry(System.Windows.Point p1, System.Windows.Point p2)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(p1, false, false);
            ctx.LineTo(p2, true, true);

            double angle = Math.Atan2(p2.Y - p1.Y, p2.X - p1.X);
            double headLen = 14.0;
            double spread = Math.PI / 6.0;
            var a1 = new System.Windows.Point(p2.X - headLen * Math.Cos(angle - spread), p2.Y - headLen * Math.Sin(angle - spread));
            var a2 = new System.Windows.Point(p2.X - headLen * Math.Cos(angle + spread), p2.Y - headLen * Math.Sin(angle + spread));

            ctx.BeginFigure(a1, false, false);
            ctx.LineTo(p2, true, true);
            ctx.LineTo(a2, true, true);
        }
        g.Freeze();
        return g;
    }

    private void UpdateUndoRedoButtons()
    {
        LmUndoBtn.IsEnabled = _undoStack.Count > 0;
        LmRedoBtn.IsEnabled = _redoStack.Count > 0;
    }

    private void LmUndoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_undoStack.Count == 0) return;
        var item = _undoStack.Pop();
        _isReplayingHistory = true;
        try
        {
            if (item.Kind == MarkupActionKind.AddStroke && item.Stroke != null)
                OverlayInkCanvas.Strokes.Remove(item.Stroke);
            else if (item.Kind == MarkupActionKind.EraseStroke && item.Stroke != null && !OverlayInkCanvas.Strokes.Contains(item.Stroke))
                OverlayInkCanvas.Strokes.Add(item.Stroke);
            else if (item.Kind == MarkupActionKind.AddShape && item.Shape != null)
                OverlayShapesCanvas.Children.Remove(item.Shape);
        }
        finally
        {
            _isReplayingHistory = false;
        }
        _redoStack.Push(item);
        UpdateUndoRedoButtons();
    }

    private void LmRedoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_redoStack.Count == 0) return;
        var item = _redoStack.Pop();
        _isReplayingHistory = true;
        try
        {
            if (item.Kind == MarkupActionKind.AddStroke && item.Stroke != null && !OverlayInkCanvas.Strokes.Contains(item.Stroke))
                OverlayInkCanvas.Strokes.Add(item.Stroke);
            else if (item.Kind == MarkupActionKind.EraseStroke && item.Stroke != null)
                OverlayInkCanvas.Strokes.Remove(item.Stroke);
            else if (item.Kind == MarkupActionKind.AddShape && item.Shape != null)
                OverlayShapesCanvas.Children.Add(item.Shape);
        }
        finally
        {
            _isReplayingHistory = false;
        }
        _undoStack.Push(item);
        UpdateUndoRedoButtons();
    }

    private void LmDeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (OverlayInkCanvas.Strokes.Count > 0 || OverlayShapesCanvas.Children.Count > 0)
        {
            _isReplayingHistory = true;
            OverlayInkCanvas.Strokes.Clear();
            _isReplayingHistory = false;
            OverlayShapesCanvas.Children.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            UpdateUndoRedoButtons();
        }
        else
        {
            ExitLiveMarkupStage(clearSelection: true);
        }
    }

    private void LmCaptureDropBtn_Click(object sender, RoutedEventArgs e)
    {
        LmCaptureMenu.PlacementTarget = LmCaptureDropBtn;
        LmCaptureMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        LmCaptureMenu.IsOpen = true;
    }

    private void LmCaptureBtn_Click(object sender, RoutedEventArgs e) => FinishLiveMarkup(ScreenshotCompletionAction.Capture);
    private void LmSaveToBtn_Click(object sender, RoutedEventArgs e) => FinishLiveMarkup(ScreenshotCompletionAction.SaveTo);
    private void LmCopyOnlyBtn_Click(object sender, RoutedEventArgs e) => FinishLiveMarkup(ScreenshotCompletionAction.CopyOnly);

    private void FinishLiveMarkup(ScreenshotCompletionAction action)
    {
        if (_frozenBitmap == null || _selectionDip.IsEmpty) return;

        int relX = (int)Math.Round(_selectionDip.Left * _dpiX);
        int relY = (int)Math.Round(_selectionDip.Top * _dpiY);
        int physW = Math.Max(1, (int)Math.Round(_selectionDip.Width * _dpiX));
        int physH = Math.Max(1, (int)Math.Round(_selectionDip.Height * _dpiY));

        var baseCrop = ScreenshotService.CropRectangle(_frozenBitmap, relX, relY, physW, physH);

        // Composite Ink + Shapes cleanly at full native physical resolution
        if (OverlayInkCanvas.Strokes.Count > 0 || OverlayShapesCanvas.Children.Count > 0)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawImage(baseCrop, new Rect(0, 0, physW, physH));
                dc.PushTransform(new ScaleTransform(_dpiX, _dpiY));
                OverlayInkCanvas.Strokes.Draw(dc);
                if (OverlayShapesCanvas.Children.Count > 0)
                {
                    var vb = new VisualBrush(OverlayShapesCanvas) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
                    dc.DrawRectangle(vb, null, new Rect(0, 0, _selectionDip.Width, _selectionDip.Height));
                }
                dc.Pop();
            }
            var rtb = new RenderTargetBitmap(physW, physH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            CapturedScreenshot = rtb;
        }
        else
        {
            CapturedScreenshot = baseCrop;
        }

        WasQuickMarkupCapture = true;
        ScreenshotAction = action;
        DialogResult = true;
        Close();
    }

    private void FinishScreenshotRect(Rect rectDip, ScreenshotCompletionAction action)
    {
        if (_frozenBitmap == null) return;
        int relX = (int)Math.Round(rectDip.Left * _dpiX);
        int relY = (int)Math.Round(rectDip.Top * _dpiY);
        int physW = Math.Max(1, (int)Math.Round(rectDip.Width * _dpiX));
        int physH = Math.Max(1, (int)Math.Round(rectDip.Height * _dpiY));

        CapturedScreenshot = ScreenshotService.CropRectangle(_frozenBitmap, relX, relY, physW, physH);
        WasQuickMarkupCapture = false;
        ScreenshotAction = action;
        DialogResult = true;
        Close();
    }

    private void FinishScreenshotFreeform()
    {
        if (_frozenBitmap == null) return;
        var physPts = _freeformDipPts
            .Select(p => new System.Drawing.Point((int)Math.Round(p.X * _dpiX), (int)Math.Round(p.Y * _dpiY)))
            .ToList();
        CapturedScreenshot = ScreenshotService.CropFreeform(_frozenBitmap, physPts);
        WasQuickMarkupCapture = false;
        ScreenshotAction = ScreenshotCompletionAction.Capture;
        DialogResult = true;
        Close();
    }

    // ==================== TOP TOOLBAR HANDLERS ====================

    private void QuickMarkupToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _quickMarkupEnabled = QuickMarkupToggleBtn.IsChecked == true;
        SettingsService.Current.QuickMarkupEnabled = _quickMarkupEnabled;
        SettingsService.Save();
        if (!_quickMarkupEnabled && _inLiveMarkupStage)
        {
            ExitLiveMarkupStage(clearSelection: true);
        }
        else if (!_inLiveMarkupStage)
        {
            ApplyModeUi();
        }
    }

    private void ModeCameraBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRecordingMode) return;
        _isRecordingMode = false;
        _captureMode = SettingsService.Current.GetActiveCaptureMode(isRecordingMode: false);
        SettingsService.Current.IsRecordingMode = false;
        SettingsService.Save();
        ApplyModeUi();
    }

    private void ModeVideoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecordingMode) return;
        _isRecordingMode = true;
        _captureMode = SettingsService.Current.GetActiveCaptureMode(isRecordingMode: true);
        SettingsService.Current.IsRecordingMode = true;
        SettingsService.Save();
        ApplyModeUi();
    }

    private void OverlayModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (OverlayModeComboBox.SelectedItem is CaptureModeChoice choice)
        {
            _captureMode = choice.Mode;
            SettingsService.Current.SetActiveCaptureMode(_isRecordingMode, choice.Mode);
            SettingsService.Save();
            ApplyModeUi();
        }
    }

    private void FpsMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        FpsContextMenu.PlacementTarget = FpsMenuBtn;
        FpsContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        FpsContextMenu.IsOpen = true;
    }

    private void FpsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && int.TryParse(mi.Tag?.ToString(), out int fps))
        {
            SettingsService.Current.TargetFps = fps;
            SettingsService.Save();
            FpsBtnLabel.Text = $"{fps} fps";
        }
    }

    private void AudioToggle_Click(object sender, RoutedEventArgs e)
    {
        UpdateAudioIcons();
        SettingsService.Current.IncludeMicrophoneByDefault = MicToggle.IsChecked == true;
        SettingsService.Current.IncludeSystemAudioByDefault = SysAudioToggle.IsChecked == true;
        SettingsService.Save();
    }

    private async void StartRecBtn_Click(object sender, RoutedEventArgs e) => await BeginCountdownAndConfirmAsync();

    private async Task BeginCountdownAndConfirmAsync()
    {
        if (_countingDown || !_isRecordingMode || _selectionDip.IsEmpty || _selectionDip.Width < 16 || _selectionDip.Height < 16)
            return;

        _countingDown = true;
        FloatingToolbar.Visibility = Visibility.Collapsed;
        HelperTextBlock.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Collapsed;
        SetHandlesVisibility(Visibility.Collapsed);

        int rawLeft = _virtPhys.Left + (int)Math.Round(_selectionDip.Left * _dpiX);
        int rawTop = _virtPhys.Top + (int)Math.Round(_selectionDip.Top * _dpiY);
        int rawRight = _virtPhys.Left + (int)Math.Round(_selectionDip.Right * _dpiX);
        int rawBottom = _virtPhys.Top + (int)Math.Round(_selectionDip.Bottom * _dpiY);

        int physX = Math.Clamp(rawLeft, _virtPhys.Left, Math.Max(_virtPhys.Left, _virtPhys.Right - 16));
        int physY = Math.Clamp(rawTop, _virtPhys.Top, Math.Max(_virtPhys.Top, _virtPhys.Bottom - 16));
        int clampedRight = Math.Clamp(rawRight, Math.Min(physX + 16, _virtPhys.Right), _virtPhys.Right);
        int clampedBottom = Math.Clamp(rawBottom, Math.Min(physY + 16, _virtPhys.Bottom), _virtPhys.Bottom);
        int physW = Math.Max(16, (clampedRight - physX) & ~1);
        int physH = Math.Max(16, (clampedBottom - physY) & ~1);
        if (physX + physW > _virtPhys.Right) physW = Math.Max(16, (_virtPhys.Right - physX) & ~1);
        if (physY + physH > _virtPhys.Bottom) physH = Math.Max(16, (_virtPhys.Bottom - physY) & ~1);

        var s = SettingsService.Current;
        s.LastRegionX = physX;
        s.LastRegionY = physY;
        s.LastRegionWidth = physW;
        s.LastRegionHeight = physH;
        s.IncludeMicrophoneByDefault = MicToggle.IsChecked == true;
        s.IncludeSystemAudioByDefault = SysAudioToggle.IsChecked == true;
        SettingsService.Save();

        if (s.CountdownSeconds > 0)
        {
            _countdownCts?.Cancel();
            _countdownCts?.Dispose();
            _countdownCts = new CancellationTokenSource();
            var ct = _countdownCts.Token;

            double cx = _selectionDip.Left + _selectionDip.Width / 2.0;
            double cy = _selectionDip.Top + _selectionDip.Height / 2.0;
            Canvas.SetLeft(CountdownBadge, cx - CountdownBadge.Width / 2.0);
            Canvas.SetTop(CountdownBadge, cy - CountdownBadge.Height / 2.0);

            CountdownCanvas.Visibility = Visibility.Visible;
            try
            {
                for (int c = s.CountdownSeconds; c >= 1; c--)
                {
                    if (ct.IsCancellationRequested || !IsVisible) return;
                    CountdownText.Text = c.ToString();
                    await Task.Delay(1000, ct);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                CountdownCanvas.Visibility = Visibility.Collapsed;
            }

            if (ct.IsCancellationRequested || !IsVisible) return;
        }

        ResultConfig = new RecordingConfig(
            X: physX,
            Y: physY,
            Width: physW,
            Height: physH,
            Fps: s.TargetFps,
            RecordSystemAudio: s.IncludeSystemAudioByDefault,
            RecordMicrophone: s.IncludeMicrophoneByDefault,
            IncludeCursor: s.IncludeCursorInRecording,
            PreferHardware: s.PreferHardwareEncoding,
            QualityCq: s.RecordingQualityCq);

        DialogResult = true;
        Close();
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        _countdownCts?.Cancel();
        DialogResult = false;
        Close();
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _countdownCts?.Cancel();
            DialogResult = false;
            Close();
            return;
        }

        if (_subMode == OverlaySubMode.TextExtractor)
        {
            if (ctrl && e.Key == Key.C)
            {
                e.Handled = true;
                if (_selectedOcrTokens.Count > 0)
                    CopySelectedOcrTextAndClose();
                else if (_ocrResult != null && _ocrResult.Lines.Count > 0)
                    CopyAllOcrTextAndClose(_ocrResult);
                return;
            }
            return;
        }

        if (_subMode == OverlaySubMode.ColorPicker)
        {
            return;
        }

        // Ctrl+E toggles Quick Markup (exact native Snipping Tool shortcut)
        if (ctrl && e.Key == Key.E && !_isRecordingMode)
        {
            e.Handled = true;
            QuickMarkupToggleBtn.IsChecked = !_quickMarkupEnabled;
            QuickMarkupToggleBtn_Click(QuickMarkupToggleBtn, new RoutedEventArgs());
            return;
        }

        if (_inLiveMarkupStage)
        {
            if (ctrl && e.Key == Key.Enter) { e.Handled = true; FinishLiveMarkup(ScreenshotCompletionAction.Capture); return; }
            if (ctrl && e.Key == Key.S)     { e.Handled = true; FinishLiveMarkup(ScreenshotCompletionAction.SaveTo); return; }
            if (ctrl && e.Key == Key.C)     { e.Handled = true; FinishLiveMarkup(ScreenshotCompletionAction.CopyOnly); return; }
            if (ctrl && e.Key == Key.Z)     { e.Handled = true; LmUndoBtn_Click(this, new RoutedEventArgs()); return; }
            if (ctrl && e.Key == Key.Y)     { e.Handled = true; LmRedoBtn_Click(this, new RoutedEventArgs()); return; }
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (_isRecordingMode && StartRecBtn.IsEnabled)
                await BeginCountdownAndConfirmAsync();
            else if (!_isRecordingMode && _captureMode == 2)
            {
                SelectMonitorRect(_monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault());
                if (_quickMarkupEnabled) EnterLiveMarkupStage(_selectionDip);
                else FinishScreenshotRect(_selectionDip, ScreenshotCompletionAction.Capture);
            }
        }
    }

    // ==================== TEXT EXTRACTOR (NATIVE OCR OVERLAY) ====================

    private void TextExtractorModeBtn_Click(object sender, RoutedEventArgs e)
    {
        EnterTextExtractorMode();
    }

    private void EnterTextExtractorMode()
    {
        EnsureFrozenScreenCaptured();
        OcrService.WarmUpAsync();
        ExitLiveMarkupStage(clearSelection: true);
        _subMode = OverlaySubMode.TextExtractor;
        ClearOcrOverlayResults();

        FrozenScreenImage.Visibility = Visibility.Visible;
        DimOverlayCanvas.Visibility = Visibility.Visible;
        FloatingToolbar.Visibility = Visibility.Collapsed;
        ColorPickerToolbar.Visibility = Visibility.Collapsed;
        ColorPickerLoupe.Visibility = Visibility.Collapsed;
        WindowHoverBorder.Visibility = Visibility.Collapsed;
        FreeformPolyline.Visibility = Visibility.Collapsed;

        var s = SettingsService.Current;
        _updatingUi = true;
        TeAutoCopyMenuItem.IsChecked = s.OcrAutoCopyAllText;
        TeRemoveLineBreaksMenuItem.IsChecked = s.OcrRemoveLineBreaks;
        _updatingUi = false;

        TeCopyAllBtn.IsEnabled = true;
        TeCopyAllLabel.Text = "複製所有文字";
        TextExtractorToolbar.Visibility = Visibility.Visible;
        PositionSubModeToolbar(TextExtractorToolbar);

        _selectionDip = Rect.Empty;
        HelperTextBlock.Text = "拖曳以選取要擷取文字的區域";
        UpdateSelectionVisuals();
        RootGrid.Cursor = Cursors.Cross;
    }

    private void TeBackBtn_Click(object sender, RoutedEventArgs e) => ExitSubModeToNormal();

    private void TeMoreBtn_Click(object sender, RoutedEventArgs e)
    {
        if (TeMoreBtn.ContextMenu != null)
        {
            TeMoreBtn.ContextMenu.PlacementTarget = TeMoreBtn;
            TeMoreBtn.ContextMenu.IsOpen = true;
        }
    }

    private void TePreferenceMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        var s = SettingsService.Current;
        s.OcrAutoCopyAllText = TeAutoCopyMenuItem.IsChecked;
        s.OcrRemoveLineBreaks = TeRemoveLineBreaksMenuItem.IsChecked;
        SettingsService.Save();
    }

    private async void TeCopyAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isOcrScanning) return;
        if (_ocrResult != null && _ocrResult.Lines.Count > 0)
        {
            CopyAllOcrTextAndClose(_ocrResult);
            return;
        }

        // No region scanned yet: scan the primary monitor (matching native Text Extractor quick copy)
        var prim = _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault();
        Rect targetDip = prim != null
            ? new Rect((prim.Left - _virtPhys.Left) / _dpiX, (prim.Top - _virtPhys.Top) / _dpiY, prim.Width / _dpiX, prim.Height / _dpiY)
            : new Rect(0, 0, ActualWidth, ActualHeight);

        _selectionDip = ClampRect(targetDip);
        UpdateSelectionVisuals();
        await RunOverlayOcrForRegionAsync(_selectionDip, forceCopyAllAndClose: true);
    }

    private async Task RunOverlayOcrForRegionAsync(Rect rectDip, bool forceCopyAllAndClose)
    {
        if (_frozenBitmap == null) return;

        try { _ocrCts?.Cancel(); _ocrCts?.Dispose(); } catch { }
        _ocrCts = new CancellationTokenSource();
        var ct = _ocrCts.Token;

        _isOcrScanning = true;
        TeCopyAllBtn.IsEnabled = false;
        TeCopyAllLabel.Text = "正在辨識文字...";
        OcrSelectionCopyPill.Visibility = Visibility.Collapsed;
        OcrOverlayCanvas.Visibility = Visibility.Collapsed;
        StartOcrScanningAnimation(rectDip);

        try
        {
            int relX = (int)Math.Round(rectDip.Left * _dpiX);
            int relY = (int)Math.Round(rectDip.Top * _dpiY);
            int physW = Math.Max(1, (int)Math.Round(rectDip.Width * _dpiX));
            int physH = Math.Max(1, (int)Math.Round(rectDip.Height * _dpiY));

            var cropped = ScreenshotService.CropRectangle(_frozenBitmap, relX, relY, physW, physH);
            var result = await OcrService.RecognizeAsync(cropped, ct);
            if (ct.IsCancellationRequested || _subMode != OverlaySubMode.TextExtractor)
                return;

            StopOcrScanningAnimation();
            _isOcrScanning = false;
            _ocrResult = result;

            if (!result.Success)
            {
                TeCopyAllBtn.IsEnabled = true;
                TeCopyAllLabel.Text = "複製所有文字";
                HelperTextBlock.Text = result.ErrorMessage ?? "文字辨識失敗";
                HelperTextBlock.Visibility = Visibility.Visible;
                return;
            }

            if (result.Lines.Count == 0 || string.IsNullOrWhiteSpace(result.FullText))
            {
                TeCopyAllBtn.IsEnabled = false;
                TeCopyAllLabel.Text = "未偵測到文字";
                return;
            }

            if (forceCopyAllAndClose || SettingsService.Current.OcrAutoCopyAllText)
            {
                CopyAllOcrTextAndClose(result);
                return;
            }

            TeCopyAllBtn.IsEnabled = true;
            TeCopyAllLabel.Text = "複製所有文字";
            RenderOverlayOcrTokens(rectDip, result, cropped.PixelWidth, cropped.PixelHeight);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                StopOcrScanningAnimation();
                _isOcrScanning = false;
                TeCopyAllBtn.IsEnabled = true;
                TeCopyAllLabel.Text = "複製所有文字";
                HelperTextBlock.Text = $"辨識錯誤：{ex.Message}";
                HelperTextBlock.Visibility = Visibility.Visible;
            }
        }
    }

    private void StartOcrScanningAnimation(Rect rectDip)
    {
        StopOcrScanningAnimation();
        Canvas.SetLeft(OcrScanningBorder, rectDip.Left);
        Canvas.SetTop(OcrScanningBorder, rectDip.Top);
        OcrScanningBorder.Width = Math.Max(8, rectDip.Width);
        OcrScanningBorder.Height = Math.Max(8, rectDip.Height);
        OcrScanningBorder.Visibility = Visibility.Visible;

        var sb = new Storyboard();

        var rotateAnim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.4))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(rotateAnim, OcrScanBorderRotate);
        Storyboard.SetTargetProperty(rotateAnim, new PropertyPath(RotateTransform.AngleProperty));
        sb.Children.Add(rotateAnim);

        var shimmerAnim = new DoubleAnimation(-1.2, 1.2, TimeSpan.FromSeconds(1.1))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(shimmerAnim, OcrScanShimmerTranslate);
        Storyboard.SetTargetProperty(shimmerAnim, new PropertyPath(TranslateTransform.XProperty));
        sb.Children.Add(shimmerAnim);

        _ocrScanStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void StopOcrScanningAnimation()
    {
        if (_ocrScanStoryboard != null)
        {
            try { _ocrScanStoryboard.Remove(this); } catch { }
            _ocrScanStoryboard = null;
        }
        if (OcrScanningBorder != null)
            OcrScanningBorder.Visibility = Visibility.Collapsed;
    }

    private void RenderOverlayOcrTokens(Rect rectDip, OcrRecognitionResult result, int imgPxW, int imgPxH)
    {
        OcrBoxesHost.Children.Clear();
        _ocrTokens.Clear();
        _selectedOcrTokens.Clear();
        OcrSelectionCopyPill.Visibility = Visibility.Collapsed;

        if (imgPxW <= 0 || imgPxH <= 0) return;

        Canvas.SetLeft(OcrRegionDimRect, rectDip.Left);
        Canvas.SetTop(OcrRegionDimRect, rectDip.Top);
        OcrRegionDimRect.Width = rectDip.Width;
        OcrRegionDimRect.Height = rectDip.Height;

        double scaleX = rectDip.Width / imgPxW;
        double scaleY = rectDip.Height / imgPxH;

        for (int lineIdx = 0; lineIdx < result.Lines.Count; lineIdx++)
        {
            var line = result.Lines[lineIdx];
            var words = line.Words.Count > 0
                ? line.Words
                : (line.BoundsPx.IsEmpty ? [] : new List<OcrWordResult> { new(line.Text, line.BoundsPx) });

            for (int wordIdx = 0; wordIdx < words.Count; wordIdx++)
            {
                var w = words[wordIdx];
                if (w.BoundsPx.IsEmpty || w.BoundsPx.Width <= 0 || w.BoundsPx.Height <= 0) continue;

                double left = rectDip.Left + w.BoundsPx.Left * scaleX - 2;
                double top = rectDip.Top + w.BoundsPx.Top * scaleY - 1;
                double width = Math.Max(8, w.BoundsPx.Width * scaleX + 4);
                double height = Math.Max(8, w.BoundsPx.Height * scaleY + 2);
                var boundsDip = new Rect(left, top, width, height);

                var border = new Border
                {
                    Width = width,
                    Height = height,
                    CornerRadius = new CornerRadius(4),
                    Background = OcrBoxNormalBg,
                    BorderBrush = OcrBoxNormalBorder,
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.IBeam,
                    IsHitTestVisible = true
                };
                Canvas.SetLeft(border, left);
                Canvas.SetTop(border, top);

                var token = new OcrOverlayToken(lineIdx, wordIdx, w.Text, boundsDip, border);
                border.MouseEnter += (_, _) =>
                {
                    if (!_selectedOcrTokens.Contains(token))
                    {
                        border.Background = OcrBoxHoverBg;
                        border.BorderBrush = OcrBoxHoverBorder;
                    }
                };
                border.MouseLeave += (_, _) =>
                {
                    if (!_selectedOcrTokens.Contains(token))
                    {
                        border.Background = OcrBoxNormalBg;
                        border.BorderBrush = OcrBoxNormalBorder;
                    }
                };

                _ocrTokens.Add(token);
                OcrBoxesHost.Children.Add(border);
            }
        }

        OcrOverlayCanvas.Visibility = Visibility.Visible;
    }

    private void UpdateOcrDragSelection(Rect dragRect)
    {
        _selectedOcrTokens.Clear();
        foreach (var token in _ocrTokens)
        {
            bool hit = token.BoundsDip.IntersectsWith(dragRect);
            if (hit)
            {
                _selectedOcrTokens.Add(token);
                if (!ReferenceEquals(token.Visual.Background, OcrBoxSelectedBg))
                {
                    token.Visual.Background = OcrBoxSelectedBg;
                    token.Visual.BorderBrush = OcrBoxSelectedBorder;
                }
            }
            else if (!ReferenceEquals(token.Visual.Background, OcrBoxNormalBg))
            {
                token.Visual.Background = OcrBoxNormalBg;
                token.Visual.BorderBrush = OcrBoxNormalBorder;
            }
        }
    }

    private void SelectSingleOcrTokenAt(System.Windows.Point ptDip)
    {
        _selectedOcrTokens.Clear();
        OcrOverlayToken? hitToken = _ocrTokens.FirstOrDefault(t => t.BoundsDip.Contains(ptDip));

        foreach (var token in _ocrTokens)
        {
            bool selected = hitToken != null && token.LineIndex == hitToken.LineIndex;
            if (selected)
            {
                _selectedOcrTokens.Add(token);
                token.Visual.Background = OcrBoxSelectedBg;
                token.Visual.BorderBrush = OcrBoxSelectedBorder;
            }
            else
            {
                token.Visual.Background = OcrBoxNormalBg;
                token.Visual.BorderBrush = OcrBoxNormalBorder;
            }
        }
    }

    private void PositionOcrSelectionCopyPill()
    {
        if (_selectedOcrTokens.Count == 0)
        {
            OcrSelectionCopyPill.Visibility = Visibility.Collapsed;
            return;
        }

        double minX = _selectedOcrTokens.Min(t => t.BoundsDip.Left);
        double maxX = _selectedOcrTokens.Max(t => t.BoundsDip.Right);
        double minY = _selectedOcrTokens.Min(t => t.BoundsDip.Top);
        double maxY = _selectedOcrTokens.Max(t => t.BoundsDip.Bottom);

        OcrSelectionCopyPill.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double pillW = OcrSelectionCopyPill.DesiredSize.Width;
        double pillH = OcrSelectionCopyPill.DesiredSize.Height;

        double left = Math.Clamp((minX + maxX - pillW) / 2.0, 8, Math.Max(8, ActualWidth - pillW - 8));
        double top = maxY + 8;
        if (top + pillH > ActualHeight - 8)
            top = Math.Max(8, minY - pillH - 8);

        Canvas.SetLeft(OcrSelectionCopyPill, left);
        Canvas.SetTop(OcrSelectionCopyPill, top);
        OcrSelectionCopyPill.Visibility = Visibility.Visible;
    }

    private void OcrCopySelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        CopySelectedOcrTextAndClose();
    }

    private void CopySelectedOcrTextAndClose()
    {
        if (_selectedOcrTokens.Count == 0) return;

        var groupedLines = _selectedOcrTokens
            .OrderBy(t => t.LineIndex)
            .ThenBy(t => t.WordIndex)
            .GroupBy(t => t.LineIndex)
            .Select(g => OcrService.JoinWordsInLine(g.Select(t => t.Text)));

        string text = OcrService.FormatJoinedText(groupedLines, SettingsService.Current.OcrRemoveLineBreaks);
        if (string.IsNullOrEmpty(text)) return;

        ClipboardService.TrySetText(text);
        ExtractedTextResult = text;
        DialogResult = true;
    }

    private void CopyAllOcrTextAndClose(OcrRecognitionResult result)
    {
        string text = OcrService.FormatJoinedText(
            result.Lines.Select(l => l.Text),
            SettingsService.Current.OcrRemoveLineBreaks);
        if (string.IsNullOrEmpty(text)) return;

        ClipboardService.TrySetText(text);
        ExtractedTextResult = text;
        DialogResult = true;
    }

    private void ClearOcrOverlayResults()
    {
        StopOcrScanningAnimation();
        try { _ocrCts?.Cancel(); _ocrCts?.Dispose(); } catch { }
        _ocrCts = null;
        _isOcrScanning = false;
        _ocrResult = null;
        _ocrTokens.Clear();
        _selectedOcrTokens.Clear();
        if (OcrBoxesHost != null) OcrBoxesHost.Children.Clear();
        if (OcrOverlayCanvas != null) OcrOverlayCanvas.Visibility = Visibility.Collapsed;
        if (OcrDragMarquee != null) OcrDragMarquee.Visibility = Visibility.Collapsed;
        if (OcrSelectionCopyPill != null) OcrSelectionCopyPill.Visibility = Visibility.Collapsed;
        if (_subMode == OverlaySubMode.TextExtractor && TeCopyAllBtn != null && TeCopyAllLabel != null)
        {
            TeCopyAllBtn.IsEnabled = true;
            TeCopyAllLabel.Text = "複製所有文字";
        }
    }

    // ==================== COLOR PICKER (NATIVE EYEDROPPER OVERLAY) ====================

    private void ColorPickerModeBtn_Click(object sender, RoutedEventArgs e)
    {
        EnterColorPickerMode();
    }

    private void EnterColorPickerMode()
    {
        EnsureFrozenScreenCaptured();
        ExitLiveMarkupStage(clearSelection: true);
        ClearOcrOverlayResults();
        _subMode = OverlaySubMode.ColorPicker;

        FrozenScreenImage.Visibility = Visibility.Visible;
        DimOverlayCanvas.Visibility = Visibility.Collapsed;
        SelectionBorder.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Collapsed;
        HelperTextBlock.Visibility = Visibility.Collapsed;
        WindowHoverBorder.Visibility = Visibility.Collapsed;
        FreeformPolyline.Visibility = Visibility.Collapsed;
        FloatingToolbar.Visibility = Visibility.Collapsed;
        TextExtractorToolbar.Visibility = Visibility.Collapsed;

        _colorPickerFormat = SettingsService.Current.ColorPickerFormat is "RGB" or "HSL"
            ? SettingsService.Current.ColorPickerFormat
            : "HEX";

        _updatingUi = true;
        CpFormatComboBox.SelectedIndex = _colorPickerFormat switch { "RGB" => 1, "HSL" => 2, _ => 0 };
        _updatingUi = false;

        CpToolbarSwatch.Background = _cpSwatchBrush;
        CpLoupeSwatch.Background = _cpSwatchBrush;
        ColorPickerToolbar.Visibility = Visibility.Visible;
        PositionSubModeToolbar(ColorPickerToolbar);

        var curPos = Mouse.GetPosition(RootGrid);
        bool overToolbar = ColorPickerToolbar.IsMouseOver;
        ColorPickerLoupe.Visibility = overToolbar ? Visibility.Collapsed : Visibility.Visible;
        RootGrid.Cursor = overToolbar ? Cursors.Arrow : Cursors.Cross;
        if (!overToolbar)
            UpdateColorPickerAtDip(curPos);
    }

    private void CpBackBtn_Click(object sender, RoutedEventArgs e) => ExitSubModeToNormal();

    private void CpFormatComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _updatingUi || CpFormatComboBox.SelectedItem is not ComboBoxItem item) return;
        _colorPickerFormat = item.Tag?.ToString() ?? "HEX";
        SettingsService.Current.ColorPickerFormat = _colorPickerFormat;
        SettingsService.Save();
        UpdateColorPickerReadout();
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_subMode != OverlaySubMode.ColorPicker) return;
        e.Handled = true;
        string[] formats = ["HEX", "RGB", "HSL"];
        int idx = Array.IndexOf(formats, _colorPickerFormat);
        if (idx < 0) idx = 0;
        idx = (idx + (e.Delta > 0 ? -1 : 1) + formats.Length) % formats.Length;
        _colorPickerFormat = formats[idx];
        SettingsService.Current.ColorPickerFormat = _colorPickerFormat;
        SettingsService.Save();

        _updatingUi = true;
        CpFormatComboBox.SelectedIndex = idx;
        _updatingUi = false;
        UpdateColorPickerReadout();
    }

    private void UpdateColorPickerAtDip(System.Windows.Point posDip)
    {
        if (_frozenBitmap == null) return;

        int bmpW = _frozenBitmap.Width;
        int bmpH = _frozenBitmap.Height;
        int cx = Math.Clamp((int)Math.Round(posDip.X * _dpiX), 0, bmpW - 1);
        int cy = Math.Clamp((int)Math.Round(posDip.Y * _dpiY), 0, bmpH - 1);

        const int grid = 11;
        const int half = grid / 2;
        int srcLeft = Math.Max(0, cx - half);
        int srcTop = Math.Max(0, cy - half);
        int srcRight = Math.Min(bmpW, cx + half + 1);
        int srcBottom = Math.Min(bmpH, cy + half + 1);
        int lockW = Math.Max(1, srcRight - srcLeft);
        int lockH = Math.Max(1, srcBottom - srcTop);

        Array.Clear(_loupePixels, 0, _loupePixels.Length);
        var lockRect = new System.Drawing.Rectangle(srcLeft, srcTop, lockW, lockH);
        var data = _frozenBitmap.LockBits(lockRect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int copyBytes = lockW * 4;
            for (int row = 0; row < lockH; row++)
            {
                IntPtr rowPtr = data.Scan0 + row * data.Stride;
                Marshal.Copy(rowPtr, _loupeRowBuf, 0, copyBytes);
                int dstY = (srcTop + row) - (cy - half);
                for (int col = 0; col < lockW; col++)
                {
                    int dstX = (srcLeft + col) - (cx - half);
                    int dstIdx = (dstY * grid + dstX) * 4;
                    int srcIdx = col * 4;
                    _loupePixels[dstIdx + 0] = _loupeRowBuf[srcIdx + 0]; // B
                    _loupePixels[dstIdx + 1] = _loupeRowBuf[srcIdx + 1]; // G
                    _loupePixels[dstIdx + 2] = _loupeRowBuf[srcIdx + 2]; // R
                    _loupePixels[dstIdx + 3] = 255;                      // A
                }
            }
        }
        finally
        {
            _frozenBitmap.UnlockBits(data);
        }

        int centerIdx = (half * grid + half) * 4;
        _hoveredColor = System.Windows.Media.Color.FromRgb(
            _loupePixels[centerIdx + 2],
            _loupePixels[centerIdx + 1],
            _loupePixels[centerIdx + 0]);

        if (_loupeBitmap == null)
        {
            _loupeBitmap = new WriteableBitmap(grid, grid, 96, 96, PixelFormats.Bgra32, null);
            CpLoupeImage.Source = _loupeBitmap;
        }
        _loupeBitmap.WritePixels(new Int32Rect(0, 0, grid, grid), _loupePixels, grid * 4, 0);

        UpdateColorPickerReadout();

        // Position loupe near cursor without clipping off the active monitor edges
        var mon = FindMonitorAtDip(posDip);
        double monLeft = mon != null ? (mon.Left - _virtPhys.Left) / _dpiX : 0;
        double monTop = mon != null ? (mon.Top - _virtPhys.Top) / _dpiY : 0;
        double monRight = mon != null ? monLeft + (mon.Width / _dpiX) : ActualWidth;
        double monBottom = mon != null ? monTop + (mon.Height / _dpiY) : ActualHeight;

        const double loupeW = 136;
        const double loupeH = 158;
        double lx = posDip.X + 20;
        double ly = posDip.Y + 20;
        if (lx + loupeW > monRight - 8) lx = posDip.X - loupeW - 14;
        if (ly + loupeH > monBottom - 8) ly = posDip.Y - loupeH - 14;
        Canvas.SetLeft(ColorPickerLoupe, Math.Clamp(lx, monLeft + 8, Math.Max(monLeft + 8, monRight - loupeW - 8)));
        Canvas.SetTop(ColorPickerLoupe, Math.Clamp(ly, monTop + 8, Math.Max(monTop + 8, monBottom - loupeH - 8)));
    }

    private void UpdateColorPickerReadout()
    {
        _cpSwatchBrush.Color = _hoveredColor;

        string formatted = FormatColor(_hoveredColor, _colorPickerFormat);
        CpToolbarColorText.Text = formatted;
        CpLoupeText.Text = formatted;
    }

    private static string FormatColor(System.Windows.Media.Color c, string format)
    {
        if (format == "RGB")
            return $"rgb({c.R}, {c.G}, {c.B})";

        if (format == "HSL")
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double l = (max + min) / 2.0;
            double h = 0, s = 0;
            double d = max - min;
            if (d > 1e-6)
            {
                s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
                if (Math.Abs(max - r) < 1e-6) h = ((g - b) / d) + (g < b ? 6 : 0);
                else if (Math.Abs(max - g) < 1e-6) h = ((b - r) / d) + 2;
                else h = ((r - g) / d) + 4;
                h *= 60.0;
            }
            return $"hsl({Math.Round(h):F0}, {Math.Round(s * 100):F0}%, {Math.Round(l * 100):F0}%)";
        }

        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    private void PositionSubModeToolbar(FrameworkElement toolbar)
    {
        var prim = _monitors.FirstOrDefault(m => m.IsPrimary);
        double primLeftDip = prim != null ? (prim.Left - _virtPhys.Left) / _dpiX : (0 - _virtPhys.Left) / _dpiX;
        double primTopDip = prim != null ? (prim.Top - _virtPhys.Top) / _dpiY : (0 - _virtPhys.Top) / _dpiY;
        double primWidthDip = prim != null ? prim.Width / _dpiX : SystemParameters.PrimaryScreenWidth;

        toolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double tbW = toolbar.DesiredSize.Width;
        Canvas.SetLeft(toolbar, primLeftDip + (primWidthDip - tbW) / 2.0);
        Canvas.SetTop(toolbar, primTopDip + 16);
    }

    private void ExitSubModeToNormal()
    {
        ClearOcrOverlayResults();
        _subMode = OverlaySubMode.Normal;
        TextExtractorToolbar.Visibility = Visibility.Collapsed;
        ColorPickerToolbar.Visibility = Visibility.Collapsed;
        ColorPickerLoupe.Visibility = Visibility.Collapsed;
        DimOverlayCanvas.Visibility = Visibility.Visible;
        FloatingToolbar.Visibility = Visibility.Visible;
        ApplyModeUi();
    }

    // ==================== HELPERS ====================

    private Rect ClampRect(Rect r)
    {
        double l = Math.Clamp(r.Left, 0, ActualWidth);
        double t = Math.Clamp(r.Top, 0, ActualHeight);
        double right = Math.Clamp(r.Right, l, ActualWidth);
        double bottom = Math.Clamp(r.Bottom, t, ActualHeight);
        return new Rect(l, t, right - l, bottom - t);
    }

    private WindowSnapRect? FindWindowAtDip(System.Windows.Point posDip)
    {
        int px = _virtPhys.Left + (int)Math.Round(posDip.X * _dpiX);
        int py = _virtPhys.Top + (int)Math.Round(posDip.Y * _dpiY);
        foreach (var w in _windows)
        {
            if (px >= w.Left && px <= w.Left + w.Width && py >= w.Top && py <= w.Top + w.Height)
                return w;
        }
        return null;
    }

    private MonitorInfo? FindMonitorAtDip(System.Windows.Point posDip)
    {
        int px = _virtPhys.Left + (int)Math.Round(posDip.X * _dpiX);
        int py = _virtPhys.Top + (int)Math.Round(posDip.Y * _dpiY);
        MonitorInfo? primary = null;
        for (int i = 0; i < _monitors.Count; i++)
        {
            var m = _monitors[i];
            if (px >= m.Left && px <= m.Right && py >= m.Top && py <= m.Bottom)
                return m;
            if (m.IsPrimary)
                primary = m;
        }
        return primary;
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }
}
