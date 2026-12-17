namespace SnippingToolPlus.Models;

public class VideoInfo
{
    public string FilePath { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fps { get; set; } = 60.0;
    public double DurationSeconds { get; set; }
    public int TotalFrames { get; set; }
    public long FileSizeBytes { get; set; }
    public long BitrateBps { get; set; }
    public bool HasAudio { get; set; }
    public string VideoCodec { get; set; } = "h264";

    public double FrameDurationMs => Fps > 0 ? 1000.0 / Fps : 16.6667;
    public double FileSizeMb => FileSizeBytes / (1024.0 * 1024.0);

    public int TimeToFrame(double seconds)
    {
        if (TotalFrames <= 0) return 0;
        int f = (int)Math.Round(seconds * Fps);
        return Math.Clamp(f, 0, Math.Max(0, TotalFrames - 1));
    }

    public double FrameToTime(int frame)
    {
        if (Fps <= 0) return 0;
        frame = Math.Clamp(frame, 0, Math.Max(0, TotalFrames - 1));
        return frame / Fps;
    }
}

public class ExportOptions
{
    public string InputPath { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public double TargetFps { get; set; } = 60.0;
    public double Speed { get; set; } = 1.0;
    public double MaxSizeMb { get; set; } = 0; // 0 = no limit
    public bool HasAudio { get; set; } = true;
    public bool PreferNvenc { get; set; } = true;
    public double AudioVolume { get; set; } = 1.0; // 0.0 - 1.0
    public bool MuteAudio { get; set; } = false;
}
