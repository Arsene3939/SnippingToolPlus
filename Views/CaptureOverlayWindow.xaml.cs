using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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
    private enum DragAction { None, DrawNew, Move, Resize, Freeform }
    private enum MarkupActionKind { AddStroke, EraseStroke, AddShape }
    private record MarkupHistoryItem(MarkupActionKind Kind, Stroke? Stroke, UIElement? Shape);
    private sealed record CaptureModeChoice(int Mode, string Icon, string Label);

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

    public CaptureOverlayWindow(Bitmap? preCapturedScreen = null, MonitorService.RECT? preCapturedBounds = null)
    {
        InitializeComponent();

        if (preCapturedScreen != null && preCapturedBounds.HasValue)
        {
            _frozenBitmap = preCapturedScreen;
            _virtPhys = preCapturedBounds.Value;
        }
        else
        {
            var (bmp, bounds) = ScreenshotService.CaptureVirtualScreen();
            _frozenBitmap = bmp;
            _virtPhys = bounds;
        }

        FrozenScreenImage.Source = ScreenshotService.ToBitmapSource(_frozenBitmap);

        var s = SettingsService.Current;
        _isRecordingMode = s.IsRecordingMode;
        _quickMarkupEnabled = s.QuickMarkupEnabled;
        _captureMode = s.GetActiveCaptureMode(_isRecordingMode);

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

            _windows = MonitorService.GetVisibleWindows(new WindowInteropHelper(this).Handle);
            _monitors = MonitorService.GetMonitors();

            ApplyLmTool("Pen");
            ApplyModeUi();
            Activate();
            Focus();
        };

        Closed += (_, _) =>
        {
            try { _countdownCts?.Cancel(); _countdownCts?.Dispose(); } catch { }
            _countdownCts = null;
            _frozenBitmap?.Dispose();
            _frozenBitmap = null;
        };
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

    private void ApplyModeUi()
    {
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

        LiveMarkupToolbarRoot.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double barW = LiveMarkupToolbarRoot.DesiredSize.Width;
        double barH = LiveMarkupToolbarRoot.DesiredSize.Height;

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
        var fullRect = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight));
        if (_selectionDip.IsEmpty || _selectionDip.Width < 8 || _selectionDip.Height < 8)
        {
            DimOverlayPath.Data = fullRect;
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            HelperTextBlock.Visibility = (_countingDown || _dragAction == DragAction.Freeform) ? Visibility.Collapsed : Visibility.Visible;
            StartRecBtn.IsEnabled = false;
            return;
        }

        HelperTextBlock.Visibility = Visibility.Collapsed;
        var hole = new RectangleGeometry(_selectionDip);
        DimOverlayPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullRect, hole);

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
        SizeBadgeText.Text = $"{physW} × {physH}";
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

        var pos = e.GetPosition(RootGrid);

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
                _selectionDip = new Rect(
                    (hit.Left - _virtPhys.Left) / _dpiX,
                    (hit.Top - _virtPhys.Top) / _dpiY,
                    hit.Width / _dpiX,
                    hit.Height / _dpiY);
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
                WindowHoverBorder.Visibility = Visibility.Visible;
                WindowHoverBorder.Margin = new Thickness((hit.Left - _virtPhys.Left) / _dpiX, (hit.Top - _virtPhys.Top) / _dpiY, 0, 0);
                WindowHoverBorder.Width = hit.Width / _dpiX;
                WindowHoverBorder.Height = hit.Height / _dpiY;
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

        UpdateSelectionVisuals();
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragAction == DragAction.None) return;

        var action = _dragAction;
        _dragAction = DragAction.None;
        RootGrid.ReleaseMouseCapture();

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

        int physX = _virtPhys.Left + (int)Math.Round(_selectionDip.Left * _dpiX);
        int physY = _virtPhys.Top + (int)Math.Round(_selectionDip.Top * _dpiY);
        int physW = ((int)Math.Round(_selectionDip.Width * _dpiX)) & ~1;
        int physH = ((int)Math.Round(_selectionDip.Height * _dpiY)) & ~1;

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
        return _monitors.FirstOrDefault(m => px >= m.Left && px <= m.Right && py >= m.Top && py <= m.Bottom)
               ?? _monitors.FirstOrDefault(m => m.IsPrimary);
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
