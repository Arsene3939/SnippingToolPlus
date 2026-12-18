using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SnippingToolPlus.Services;

namespace SnippingToolPlus.Views;

public partial class RecordingBarWindow : Window
{
    private readonly ScreenRecorderService _recorder;
    private readonly RecordingBorderWindow _borderWindow;
    private static readonly SolidColorBrush s_pausedDotBrush = CreateFrozenBrush(0xFF, 0xB9, 0x00);
    private Brush? _recordRedBrush;
    private readonly DispatcherTimer _timer;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
    private readonly Point? _anchorDipPos;
    private bool _isTransitioning;
    private bool _isFinishing;
    private bool _allowClose;
    private bool _pendingStopAfterTransition;

    public event Action<string?>? RecordingStopped;
    public event Action? RecordingDiscarded;

    public RecordingBarWindow(ScreenRecorderService recorder, RecordingConfig config, RecordingBorderWindow borderWindow, Point? anchorDipPos = null)
    {
        InitializeComponent();
        _recorder = recorder;
        _borderWindow = borderWindow;
        _anchorDipPos = anchorDipPos;

        FpsBadgeText.Text = $"{config.Fps}fps";
        MicToggle.IsEnabled = config.RecordMicrophone;
        MicToggle.IsChecked = config.RecordMicrophone;
        SysAudioToggle.IsEnabled = config.RecordSystemAudio;
        SysAudioToggle.IsChecked = config.RecordSystemAudio;
        UpdateAudioIcons();

        SourceInitialized += (_, _) =>
        {
            WindowStyleHelper.MakeToolWindow(this);
            WindowStyleHelper.ExcludeFromCapture(this);
        };

        Loaded += (_, _) =>
        {
            // Morph in-place centered at the exact same top-center coordinate as the pre-recording pill
            if (_anchorDipPos.HasValue)
            {
                Left = _anchorDipPos.Value.X - ActualWidth / 2.0;
                Top = _anchorDipPos.Value.Y - 10; // account for 10px shadow margin
            }
            else
            {
                Left = (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2.0;
                Top = 6;
            }
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += Timer_Tick;
        _timer.Start();
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        var t = _recorder.Elapsed;
        TimerText.Text = t.Hours > 0
            ? $"{t.Hours:D2}:{t.Minutes:D2}:{t.Seconds:D2}"
            : $"{t.Minutes:D2}:{t.Seconds:D2}";

        // Exact native RecordingOverlayToolbar.xbf visual state: DurationTimerControl.Opacity = 0.6 when paused
        TimerText.Opacity = _recorder.IsPaused ? 0.6 : 1.0;
        _recordRedBrush ??= (Brush)FindResource("RecordRedBrush");
        RecStatusDot.Fill = _recorder.IsPaused ? s_pausedDotBrush : _recordRedBrush;
        RecStatusDot.Opacity = _recorder.IsPaused ? 0.6 : 1.0;
    }

    private void Pill_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private async void PauseResumeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isFinishing || _isTransitioning) return;
        _isTransitioning = true;
        PauseResumeBtn.IsEnabled = false;
        StopBtn.IsEnabled = false;
        DiscardBtn.IsEnabled = false;
        try
        {
            if (_recorder.IsPaused)
            {
                await _recorder.ResumeAsync();
                PauseIcon.Text = "\uE62E"; // PauseSolidGlyph
                PauseResumeBtn.ToolTip = "暫停錄製";
                _borderWindow.SetPausedVisual(false);
            }
            else
            {
                await _recorder.PauseAsync();
                PauseIcon.Text = "\uF5B0"; // PlaySolidGlyph
                PauseResumeBtn.ToolTip = "繼續錄製";
                _borderWindow.SetPausedVisual(true);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"切換錄影狀態失敗：{ex.Message}", "剪取工具 Plus", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isTransitioning = false;
            if (_pendingStopAfterTransition)
            {
                _pendingStopAfterTransition = false;
                _ = Dispatcher.BeginInvoke(() => StopBtn_Click(this, new RoutedEventArgs()));
            }
            else if (!_isFinishing)
            {
                PauseResumeBtn.IsEnabled = true;
                StopBtn.IsEnabled = true;
                DiscardBtn.IsEnabled = true;
            }
        }
    }

    public void ForceCloseForShutdown()
    {
        _isFinishing = true;
        _pendingStopAfterTransition = false;
        _allowClose = true;
        _timer.Stop();
        try { _borderWindow.Close(); } catch { }
        try { Close(); } catch { }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Intercept Alt+F4 or external close until Stop/Discard finishes cleanly
        if (!_allowClose)
        {
            e.Cancel = true;
            if (!_isFinishing)
            {
                if (_isTransitioning)
                    _pendingStopAfterTransition = true;
                else
                    _ = Dispatcher.BeginInvoke(() => StopBtn_Click(this, new RoutedEventArgs()));
            }
            return;
        }
        base.OnClosing(e);
    }

    private async void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isFinishing) return;
        if (_isTransitioning)
        {
            _pendingStopAfterTransition = true;
            return;
        }
        _isFinishing = true;
        StopBtn.IsEnabled = false;
        PauseResumeBtn.IsEnabled = false;
        DiscardBtn.IsEnabled = false;
        _timer.Stop();

        string? path = null;
        try
        {
            path = await _recorder.StopAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"停止錄影時發生錯誤：{ex.Message}", "剪取工具 Plus", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            var handler = RecordingStopped;
            _allowClose = true;
            try { _borderWindow.Close(); } catch { }
            try { Close(); } catch { }
            handler?.Invoke(path);
        }
    }

    private async void DiscardBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isFinishing || _isTransitioning) return;
        _isFinishing = true;
        StopBtn.IsEnabled = false;
        PauseResumeBtn.IsEnabled = false;
        DiscardBtn.IsEnabled = false;
        _timer.Stop();

        try
        {
            await _recorder.DiscardAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"捨棄錄影時發生錯誤：{ex.Message}", "剪取工具 Plus", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            var handler = RecordingDiscarded;
            _allowClose = true;
            try { _borderWindow.Close(); } catch { }
            try { Close(); } catch { }
            handler?.Invoke();
        }
    }

    private void MicToggle_Click(object sender, RoutedEventArgs e)
    {
        _recorder.MicMuted = MicToggle.IsChecked != true;
        UpdateAudioIcons();
    }

    private void SysAudioToggle_Click(object sender, RoutedEventArgs e)
    {
        _recorder.SystemAudioMuted = SysAudioToggle.IsChecked != true;
        UpdateAudioIcons();
    }

    private void UpdateAudioIcons()
    {
        MicIcon.Text = (MicToggle.IsEnabled && MicToggle.IsChecked == true) ? "\uE720" : "\uF781";
        SysAudioIcon.Text = (SysAudioToggle.IsEnabled && SysAudioToggle.IsChecked == true) ? "\uE767" : "\uE74F";
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _timer.Tick -= Timer_Tick;
        RecordingStopped = null;
        RecordingDiscarded = null;
        base.OnClosed(e);
    }
}
