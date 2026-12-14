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
    private readonly DispatcherTimer _timer;
    private readonly Point? _anchorDipPos;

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
        RecStatusDot.Fill = _recorder.IsPaused
            ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB9, 0x00))
            : (Brush)FindResource("RecordRedBrush");
        RecStatusDot.Opacity = _recorder.IsPaused ? 0.6 : 1.0;
    }

    private void Pill_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private async void PauseResumeBtn_Click(object sender, RoutedEventArgs e)
    {
        PauseResumeBtn.IsEnabled = false;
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
        finally
        {
            PauseResumeBtn.IsEnabled = true;
        }
    }

    private async void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        StopBtn.IsEnabled = false;
        PauseResumeBtn.IsEnabled = false;
        DiscardBtn.IsEnabled = false;
        _timer.Stop();

        var path = await _recorder.StopAsync();
        _borderWindow.Close();
        Close();
        RecordingStopped?.Invoke(path);
    }

    private async void DiscardBtn_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        await _recorder.DiscardAsync();
        _borderWindow.Close();
        Close();
        RecordingDiscarded?.Invoke();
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
}
