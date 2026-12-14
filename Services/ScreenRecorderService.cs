using System.Diagnostics;
using System.IO;
using System.Text;

namespace SnippingToolPlus.Services;

public record RecordingConfig(
    int X,
    int Y,
    int Width,
    int Height,
    int Fps,
    bool RecordSystemAudio,
    bool RecordMicrophone,
    bool IncludeCursor,
    bool PreferHardware,
    int QualityCq);

public sealed class ScreenRecorderService : IDisposable
{
    private record SegmentPair(string VideoPath, string? AudioWavPath, string MuxedPath);

    private RecordingConfig? _config;
    private readonly List<SegmentPair> _segments = new();
    private Process? _ffmpeg;
    private WasapiAudioMixer? _audioMixer;
    private string _sessionId = "";

    private readonly Stopwatch _activeWatch = new();
    public TimeSpan Elapsed => _activeWatch.Elapsed;
    public bool IsRecording { get; private set; }
    public bool IsPaused { get; private set; }

    public bool SystemAudioMuted
    {
        get => _audioMixer?.SystemAudioMuted ?? false;
        set { if (_audioMixer != null) _audioMixer.SystemAudioMuted = value; }
    }

    public bool MicMuted
    {
        get => _audioMixer?.MicMuted ?? false;
        set { if (_audioMixer != null) _audioMixer.MicMuted = value; }
    }

    public async Task StartAsync(RecordingConfig config)
    {
        FfmpegLocator.Initialize();

        int w = Math.Max(16, config.Width & ~1);
        int h = Math.Max(16, config.Height & ~1);
        _config = config with { Width = w, Height = h };

        _segments.Clear();
        _sessionId = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        Directory.CreateDirectory(SettingsService.TempRecordingsDir);

        _activeWatch.Reset();
        IsRecording = true;
        IsPaused = false;

        await StartSegmentAsync();
        _activeWatch.Start();
    }

    public async Task PauseAsync()
    {
        if (!IsRecording || IsPaused) return;
        IsPaused = true;
        _activeWatch.Stop();
        await StopCurrentSegmentAsync();
    }

    public async Task ResumeAsync()
    {
        if (!IsRecording || !IsPaused || _config == null) return;
        IsPaused = false;
        await StartSegmentAsync();
        _activeWatch.Start();
    }

    public async Task<string?> StopAsync()
    {
        if (!IsRecording) return null;
        IsRecording = false;
        IsPaused = false;
        _activeWatch.Stop();

        await StopCurrentSegmentAsync();

        // Mux audio into each segment (instant stream-copy video + fast AAC audio)
        var muxedFiles = new List<string>();
        foreach (var seg in _segments)
        {
            if (!File.Exists(seg.VideoPath) || new FileInfo(seg.VideoPath).Length < 512) continue;

            if (seg.AudioWavPath != null && File.Exists(seg.AudioWavPath) && new FileInfo(seg.AudioWavPath).Length > 100)
            {
                var muxArgs = $"-y -hide_banner -loglevel error -i \"{seg.VideoPath}\" -i \"{seg.AudioWavPath}\" " +
                              $"-map 0:v -map 1:a -c:v copy -c:a aac -b:a 192k -shortest -movflags +faststart \"{seg.MuxedPath}\"";
                await RunFfmpegQuietAsync(muxArgs);
                try { File.Delete(seg.VideoPath); } catch { }
                try { File.Delete(seg.AudioWavPath); } catch { }
                if (File.Exists(seg.MuxedPath)) muxedFiles.Add(seg.MuxedPath);
            }
            else
            {
                if (seg.AudioWavPath != null) try { File.Delete(seg.AudioWavPath); } catch { }
                muxedFiles.Add(seg.VideoPath);
            }
        }

        if (muxedFiles.Count == 0) return null;

        var finalPath = Path.Combine(SettingsService.TempRecordingsDir, $"Recording_{_sessionId}.mp4");
        if (muxedFiles.Count == 1)
        {
            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(muxedFiles[0], finalPath);
            return finalPath;
        }

        // Lossless concat for multi-segment (paused/resumed) recordings
        var listFile = Path.Combine(SettingsService.TempRecordingsDir, $"concat_{_sessionId}.txt");
        var sb = new StringBuilder();
        foreach (var m in muxedFiles) sb.AppendLine($"file '{m.Replace("'", "'\\''")}'");
        await File.WriteAllTextAsync(listFile, sb.ToString(), new UTF8Encoding(false));

        await RunFfmpegQuietAsync($"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{listFile}\" -c copy -movflags +faststart \"{finalPath}\"");

        try { File.Delete(listFile); } catch { }
        foreach (var m in muxedFiles) try { File.Delete(m); } catch { }

        return File.Exists(finalPath) ? finalPath : null;
    }

    public async Task DiscardAsync()
    {
        IsRecording = false;
        IsPaused = false;
        _activeWatch.Stop();
        await StopCurrentSegmentAsync();
        foreach (var seg in _segments)
        {
            try { if (File.Exists(seg.VideoPath)) File.Delete(seg.VideoPath); } catch { }
            try { if (seg.AudioWavPath != null && File.Exists(seg.AudioWavPath)) File.Delete(seg.AudioWavPath); } catch { }
            try { if (File.Exists(seg.MuxedPath)) File.Delete(seg.MuxedPath); } catch { }
        }
        _segments.Clear();
    }

    private async Task StartSegmentAsync()
    {
        if (_config == null) return;
        int idx = _segments.Count;
        var videoPath = Path.Combine(SettingsService.TempRecordingsDir, $"seg_{_sessionId}_{idx:D2}_v.mp4");
        bool useAudio = _config.RecordSystemAudio || _config.RecordMicrophone;
        string? wavPath = useAudio ? Path.Combine(SettingsService.TempRecordingsDir, $"seg_{_sessionId}_{idx:D2}_a.wav") : null;
        var muxedPath = Path.Combine(SettingsService.TempRecordingsDir, $"seg_{_sessionId}_{idx:D2}_m.mp4");
        _segments.Add(new SegmentPair(videoPath, wavPath, muxedPath));

        bool prevSysMuted = _audioMixer?.SystemAudioMuted ?? false;
        bool prevMicMuted = _audioMixer?.MicMuted ?? false;

        var monitor = FfmpegLocator.HasDdagrab
            ? MonitorService.FindContainingMonitor(_config.X, _config.Y, _config.Width, _config.Height)
            : null;
        bool useDda = monitor != null && monitor.AdapterIndex == 0;

        var args = BuildVideoFfmpegArgs(_config, videoPath, useDda, monitor);
        _ffmpeg = LaunchFfmpeg(args);

        if (useAudio && wavPath != null)
        {
            _audioMixer = new WasapiAudioMixer(wavPath, _config.RecordSystemAudio, _config.RecordMicrophone, prevSysMuted, prevMicMuted);
            _audioMixer.Start();
        }

        // Verify ddagrab didn't immediately exit (e.g. unsupported virtual display); fallback cleanly to gdigrab
        await Task.Delay(250);
        if (_ffmpeg.HasExited && _ffmpeg.ExitCode != 0 && useDda)
        {
            var fallbackArgs = BuildVideoFfmpegArgs(_config, videoPath, useDda: false, mon: null);
            _ffmpeg = LaunchFfmpeg(fallbackArgs);
        }
    }

    private static Process LaunchFfmpeg(string args)
    {
        var p = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = FfmpegLocator.FfmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            }
        };
        p.ErrorDataReceived += (_, _) => { };
        p.Start();
        p.BeginErrorReadLine();
        return p;
    }

    private static string BuildVideoFfmpegArgs(RecordingConfig cfg, string outPath, bool useDda, MonitorInfo? mon)
    {
        var sb = new StringBuilder();
        sb.Append("-y -hide_banner -loglevel warning ");

        int gop = Math.Max(15, cfg.Fps / 2);
        bool useNvenc = cfg.PreferHardware && FfmpegLocator.HasNvenc;
        int drawMouse = cfg.IncludeCursor ? 1 : 0;

        if (useDda && mon != null)
        {
            int relX = cfg.X - mon.Left;
            int relY = cfg.Y - mon.Top;
            sb.Append($"-filter_complex \"ddagrab=output_idx={mon.DxgiOutputIndex}:framerate={cfg.Fps}:offset_x={relX}:offset_y={relY}:video_size={cfg.Width}x{cfg.Height}:draw_mouse={drawMouse},hwdownload,format=bgra,format=yuv420p[v]\" -map \"[v]\" ");
        }
        else
        {
            sb.Append($"-f gdigrab -framerate {cfg.Fps} -draw_mouse {drawMouse} -offset_x {cfg.X} -offset_y {cfg.Y} -video_size {cfg.Width}x{cfg.Height} -i desktop -pix_fmt yuv420p ");
        }

        if (useNvenc)
            sb.Append($"-c:v h264_nvenc -preset p4 -tune hq -rc vbr -cq {cfg.QualityCq} -b:v 0 -g {gop} -r {cfg.Fps} ");
        else
            sb.Append($"-c:v libx264 -preset veryfast -crf {cfg.QualityCq} -g {gop} -r {cfg.Fps} ");

        sb.Append($"-movflags +faststart \"{outPath}\"");
        return sb.ToString();
    }

    private async Task StopCurrentSegmentAsync()
    {
        var proc = _ffmpeg;
        _ffmpeg = null;

        var mixer = _audioMixer;
        _audioMixer = null;

        // Stop both video and audio simultaneously so durations match closely
        var audioStopTask = Task.Run(() => mixer?.Stop());

        if (proc != null && !proc.HasExited)
        {
            try
            {
                await proc.StandardInput.WriteAsync("q");
                await proc.StandardInput.FlushAsync();
            }
            catch { }

            var exited = await Task.Run(() => proc.WaitForExit(5000));
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }

        await audioStopTask;
        proc?.Dispose();
    }

    private static async Task RunFfmpegQuietAsync(string args)
    {
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = FfmpegLocator.FfmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            }
        };
        p.ErrorDataReceived += (_, _) => { };
        p.Start();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync();
    }

    public void Dispose()
    {
        try { StopCurrentSegmentAsync().Wait(2000); } catch { }
    }
}
