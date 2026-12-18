using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SnippingToolPlus.Services;

namespace SnippingToolPlus.Views;

public partial class RecordingBorderWindow : Window
{
    private static readonly SolidColorBrush s_pausedBorderBrush = CreateFrozenBrush(0xFF, 0xB9, 0x00);
    private static readonly SolidColorBrush s_activeBorderBrush = CreateFrozenBrush(0xFF, 0x4D, 0x4D);

    private readonly int _physX, _physY, _physW, _physH;
    private const int BorderPad = 3;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public RecordingBorderWindow(int physX, int physY, int physW, int physH)
    {
        InitializeComponent();
        _physX = physX;
        _physY = physY;
        _physW = physW;
        _physH = physH;

        SourceInitialized += (_, _) =>
        {
            WindowStyleHelper.MakeClickThroughOverlay(this);
            WindowStyleHelper.ExcludeFromCapture(this);

            var hwnd = new WindowInteropHelper(this).Handle;
            WindowStyleHelper.SetWindowPos(
                hwnd,
                WindowStyleHelper.HWND_TOPMOST,
                _physX - BorderPad,
                _physY - BorderPad,
                _physW + BorderPad * 2,
                _physH + BorderPad * 2,
                WindowStyleHelper.SWP_NOACTIVATE | WindowStyleHelper.SWP_SHOWWINDOW);
        };
    }

    public void SetPausedVisual(bool paused)
    {
        BorderRect.Stroke = paused ? s_pausedBorderBrush : s_activeBorderBrush;
    }
}
