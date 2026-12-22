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

    private bool _systemAudioMuted;
    private bool _micMuted;

    public bool SystemAudioMuted
    {
        get => _systemAudioMuted;
        set
        {
            _systemAudioMuted = value;
            if (_audioMixer != null) _audioMixer.SystemAudioMuted = value;
        }
    }

    public bool MicMuted
    {
        get => _micMuted;
        set
        {
            _micMuted = value;
            if (_audioMixer != null) _audioMixer.MicMuted = value;
        }
    }

    public async Task StartAsync(RecordingConfig config)
    {
        FfmpegLocator.Initialize();

        // Clamp recording region strictly inside virtual desktop bounds so maximized/borderless game windows
        // with negative or overhanging DWM frame coordinates never trigger gdigrab/ddagrab out-of-bounds failures.
        var virt = MonitorService.GetVirtualScreenPhysicalBounds();
        int clampedLeft = Math.Clamp(config.X, virt.Left, Math.Max(virt.Left, virt.Right - 16));
        int clampedTop = Math.Clamp(config.Y, virt.Top, Math.Max(virt.Top, virt.Bottom - 16));
        int clampedRight = Math.Clamp(config.X + config.Width, Math.Min(clampedLeft + 16, virt.Right), virt.Right);
        int clampedBottom = Math.Clamp(config.Y + config.Height, Math.Min(clampedTop + 16, virt.Bottom), virt.Bottom);
        int w = Math.Max(16, (clampedRight - clampedLeft) & ~1);
        int h = Math.Max(16, (clampedBottom - clampedTop) & ~1);
        if (clampedLeft + w > virt.Right) w = Math.Max(16, (virt.Right - clampedLeft) & ~1);
        if (clampedTop + h > virt.Bottom) h = Math.Max(16, (virt.Bottom - clampedTop) & ~1);
        _config = config with { X = clampedLeft, Y = clampedTop, Width = w, Height = h };

        _segments.Clear();
        _systemAudioMuted = false;
        _micMuted = false;
        _sessionId = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        Directory.CreateDirectory(SettingsService.TempRecordingsDir);

        _activeWatch.Reset();
        IsRecording = true;
        IsPaused = false;

        try
        {
            await StartSegmentAsync();
            _activeWatch.Start();
        }
        catch
        {
            IsRecording = false;
            IsPaused = false;
            throw;
        }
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
        await StartSegmentAsync();
        IsPaused = false;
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
        string muxFaststart = _segments.Count == 1 ? "-movflags +faststart " : "";
        var muxedSegments = new List<(string path, bool hasAudio)>();
        foreach (var seg in _segments)
        {
            if (!File.Exists(seg.VideoPath) || new FileInfo(seg.VideoPath).Length < 512) continue;

            if (seg.AudioWavPath != null && File.Exists(seg.AudioWavPath) && new FileInfo(seg.AudioWavPath).Length > 100)
            {
                var muxArgs = $"-y -hide_banner -loglevel error -i \"{seg.VideoPath}\" -i \"{seg.AudioWavPath}\" " +
                              $"-map 0:v -map 1:a -c:v copy -c:a aac -b:a 192k -shortest {muxFaststart}\"{seg.MuxedPath}\"";
                bool muxOk = await RunFfmpegQuietAsync(muxArgs);
                if (muxOk && File.Exists(seg.MuxedPath) && new FileInfo(seg.MuxedPath).Length > 512)
                {
                    try { File.Delete(seg.VideoPath); } catch { }
                    try { File.Delete(seg.AudioWavPath); } catch { }
                    muxedSegments.Add((seg.MuxedPath, true));
                }
                else
                {
                    // Preserve original video segment if muxing failed so recording is not lost
                    try { if (File.Exists(seg.MuxedPath)) File.Delete(seg.MuxedPath); } catch { }
                    try { File.Delete(seg.AudioWavPath); } catch { }
                    muxedSegments.Add((seg.VideoPath, false));
                }
            }
            else
            {
                if (seg.AudioWavPath != null) try { File.Delete(seg.AudioWavPath); } catch { }
                muxedSegments.Add((seg.VideoPath, false));
            }
        }

        if (muxedSegments.Count == 0) return null;

        var finalPath = Path.Combine(SettingsService.TempRecordingsDir, $"Recording_{_sessionId}.mp4");
        _segments.Clear();
        if (muxedSegments.Count == 1)
        {
            File.Move(muxedSegments[0].path, finalPath, overwrite: true);
            return finalPath;
        }

        // Normalize stream layout before concat if some segments have audio and others do not
        bool anyHasAudio = muxedSegments.Any(s => s.hasAudio);
        bool allHaveAudio = muxedSegments.All(s => s.hasAudio);
        var concatInputs = new List<string>(muxedSegments.Count);
        var tempPaddedFiles = new List<string>();

        if (anyHasAudio && !allHaveAudio)
        {
            for (int i = 0; i < muxedSegments.Count; i++)
            {
                var seg = muxedSegments[i];
                if (seg.hasAudio)
                {
                    concatInputs.Add(seg.path);
                    continue;
                }

                var paddedPath = Path.Combine(SettingsService.TempRecordingsDir, $"seg_{_sessionId}_{i:D2}_pad.mp4");
                var padArgs = $"-y -hide_banner -loglevel error -i \"{seg.path}\" " +
                              "-f lavfi -i anullsrc=channel_layout=stereo:sample_rate=48000 " +
                              $"-map 0:v -map 1:a -c:v copy -c:a aac -b:a 192k -shortest \"{paddedPath}\"";
                bool padOk = await RunFfmpegQuietAsync(padArgs);
                if (padOk && File.Exists(paddedPath) && new FileInfo(paddedPath).Length > 512)
                {
                    concatInputs.Add(paddedPath);
                    tempPaddedFiles.Add(paddedPath);
                }
                else
                {
                    try { if (File.Exists(paddedPath)) File.Delete(paddedPath); } catch { }
                    concatInputs.Add(seg.path);
                }
            }
        }
        else
        {
            concatInputs.AddRange(muxedSegments.Select(s => s.path));
        }

        // Lossless concat for multi-segment (paused/resumed) recordings
        var listFile = Path.Combine(SettingsService.TempRecordingsDir, $"concat_{_sessionId}.txt");
        var sb = new StringBuilder();
        foreach (var m in concatInputs) sb.AppendLine($"file '{m.Replace("'", "'\\''")}'");
        await File.WriteAllTextAsync(listFile, sb.ToString(), new UTF8Encoding(false));

        bool concatOk = await RunFfmpegQuietAsync($"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{listFile}\" -c copy -movflags +faststart \"{finalPath}\"");

        // Fallback to re-encode concat if stream-copy failed (e.g. mixed codec params after hardware->software fallback)
        if (!concatOk || !File.Exists(finalPath) || new FileInfo(finalPath).Length <= 512)
        {
            try { if (File.Exists(finalPath)) File.Delete(finalPath); } catch { }
            int cq = _config?.QualityCq ?? 19;
            string audioArgs = anyHasAudio ? "-c:a aac -b:a 192k" : "-an";
            bool tryNvencConcat = (_config?.PreferHardware ?? true) && FfmpegLocator.HasNvenc;
            if (tryNvencConcat)
            {
                concatOk = await RunFfmpegQuietAsync(
                    $"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{listFile}\" -c:v h264_nvenc -preset p4 -tune hq -rc vbr -cq {cq} -b:v 0 -pix_fmt yuv420p {audioArgs} -movflags +faststart \"{finalPath}\"");
            }
            if (!concatOk || !File.Exists(finalPath) || new FileInfo(finalPath).Length <= 512)
            {
                try { if (File.Exists(finalPath)) File.Delete(finalPath); } catch { }
                concatOk = await RunFfmpegQuietAsync(
                    $"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{listFile}\" -c:v libx264 -preset veryfast -crf {cq} -pix_fmt yuv420p {audioArgs} -movflags +faststart \"{finalPath}\"");
            }
        }

        try { File.Delete(listFile); } catch { }
        foreach (var pad in tempPaddedFiles) try { File.Delete(pad); } catch { }

        if (concatOk && File.Exists(finalPath) && new FileInfo(finalPath).Length > 512)
        {
            foreach (var seg in muxedSegments) try { File.Delete(seg.path); } catch { }
            return finalPath;
        }

        // Concat failed: clean up invalid partial output and preserve segments on disk
        try { if (File.Exists(finalPath)) File.Delete(finalPath); } catch { }
        return null;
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

        var monitor = FfmpegLocator.HasDdagrab
            ? MonitorService.FindContainingMonitor(_config.X, _config.Y, _config.Width, _config.Height)
            : null;
        bool canUseDda = monitor != null && monitor.AdapterIndex == 0;
        bool preferNvenc = _config.PreferHardware && FfmpegLocator.HasNvenc;

        // Ordered fallback chain:
        // 1) ddagrab (GPU zero-copy D3D11) + nvenc
        // 2) ddagrab (hwdownload) + nvenc (hybrid iGPU+dGPU fallback)
        // 3) gdigrab + nvenc
        // 4) ddagrab + libx264
        // 5) gdigrab + libx264
        var attempts = new List<(bool useDda, bool ddaZeroCopy, bool useNvenc)>();
        if (canUseDda && preferNvenc)
        {
            attempts.Add((true, true, true));
            attempts.Add((true, false, true));
            attempts.Add((false, false, true));
            attempts.Add((true, false, false));
            attempts.Add((false, false, false));
        }
        else if (preferNvenc)
        {
            attempts.Add((false, false, true));
            attempts.Add((false, false, false));
        }
        else if (canUseDda)
        {
            attempts.Add((true, false, false));
            attempts.Add((false, false, false));
        }
        else
        {
            attempts.Add((false, false, false));
        }

        Process? startedProc = null;
        bool anyNvencAttempted = false;
        bool anyNvencSucceeded = false;
        string lastError = "";

        foreach (var (useDda, ddaZeroCopy, useNvenc) in attempts)
        {
            if (useNvenc) anyNvencAttempted = true;
            var args = BuildVideoFfmpegArgs(_config, videoPath, useDda, ddaZeroCopy, useDda ? monitor : null, useNvenc);
            Process proc;
            StringBuilder errBuf;
            object errLock;
            try
            {
                (proc, errBuf, errLock) = LaunchFfmpeg(args);
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                continue;
            }

            await Task.WhenAny(proc.WaitForExitAsync(), Task.Delay(250));
            if (!proc.HasExited)
            {
                startedProc = proc;
                if (useNvenc) anyNvencSucceeded = true;
                break;
            }

            try { proc.WaitForExit(); } catch { }
            lock (errLock)
            {
                var errText = errBuf.ToString().Trim();
                if (!string.IsNullOrEmpty(errText))
                    lastError = errText;
            }
            try { proc.Dispose(); } catch { }
            try { if (File.Exists(videoPath)) File.Delete(videoPath); } catch { }
        }

        if (anyNvencAttempted && !anyNvencSucceeded && startedProc != null)
        {
            FfmpegLocator.MarkNvencUnavailable();
        }

        if (startedProc == null)
        {
            _segments.RemoveAt(_segments.Count - 1);
            string detail = string.IsNullOrWhiteSpace(lastError) ? "" : $"\n\nFFmpeg 錯誤訊息：{lastError}";
            throw new InvalidOperationException($"無法啟動 FFmpeg 螢幕錄製，請確認 FFmpeg 安裝正常且有足夠的系統權限。{detail}");
        }

        _ffmpeg = startedProc;

        if (useAudio && wavPath != null)
        {
            _audioMixer = new WasapiAudioMixer(wavPath, _config.RecordSystemAudio, _config.RecordMicrophone, _systemAudioMuted, _micMuted);
            _audioMixer.Start();
        }
    }

    private static (Process Proc, StringBuilder ErrBuf, object ErrLock) LaunchFfmpeg(string args)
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
                RedirectStandardOutput = false,
            }
        };
        var errBuf = new StringBuilder();
        var errLock = new object();
        p.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            lock (errLock)
            {
                if (errBuf.Length < 1024)
                    errBuf.AppendLine(e.Data);
            }
        };
        try
        {
            p.Start();
            p.BeginErrorReadLine();
            return (p, errBuf, errLock);
        }
        catch
        {
            p.Dispose();
            throw;
        }
    }

    private static string BuildVideoFfmpegArgs(RecordingConfig cfg, string outPath, bool useDda, bool ddaZeroCopy, MonitorInfo? mon, bool useNvenc)
    {
        var sb = new StringBuilder();
        sb.Append("-y -hide_banner -loglevel warning ");

        int gop = Math.Max(15, cfg.Fps / 2);
        int drawMouse = cfg.IncludeCursor ? 1 : 0;

        if (useDda && mon != null)
        {
            int relX = cfg.X - mon.Left;
            int relY = cfg.Y - mon.Top;
            if (ddaZeroCopy && useNvenc)
            {
                // Zero-copy D3D11 GPU surface directly into h264_nvenc (no CPU hwdownload or swscale)
                sb.Append($"-init_hw_device d3d11va -filter_complex \"ddagrab=output_idx={mon.DxgiOutputIndex}:framerate={cfg.Fps}:offset_x={relX}:offset_y={relY}:video_size={cfg.Width}x{cfg.Height}:draw_mouse={drawMouse}:output_fmt=bgra[v]\" -map \"[v]\" ");
            }
            else
            {
                sb.Append($"-filter_complex \"ddagrab=output_idx={mon.DxgiOutputIndex}:framerate={cfg.Fps}:offset_x={relX}:offset_y={relY}:video_size={cfg.Width}x{cfg.Height}:draw_mouse={drawMouse},hwdownload,format=bgra,format=yuv420p[v]\" -map \"[v]\" ");
            }
        }
        else
        {
            sb.Append($"-f gdigrab -framerate {cfg.Fps} -draw_mouse {drawMouse} -offset_x {cfg.X} -offset_y {cfg.Y} -video_size {cfg.Width}x{cfg.Height} -i desktop -pix_fmt yuv420p ");
        }

        if (useNvenc)
            sb.Append($"-c:v h264_nvenc -preset p4 -tune hq -rc vbr -cq {cfg.QualityCq} -b:v 0 -g {gop} -r {cfg.Fps} ");
        else
            sb.Append($"-c:v libx264 -preset veryfast -crf {cfg.QualityCq} -g {gop} -r {cfg.Fps} ");

        sb.Append($"\"{outPath}\"");
        return sb.ToString();
    }

    private async Task StopCurrentSegmentAsync()
    {
        var proc = Interlocked.Exchange(ref _ffmpeg, null);
        var mixer = Interlocked.Exchange(ref _audioMixer, null);

        // Stop both video and audio simultaneously so durations match closely
        var audioStopTask = Task.Run(() => mixer?.Dispose());

        if (proc != null && !proc.HasExited)
        {
            try
            {
                await proc.StandardInput.WriteAsync("q").ConfigureAwait(false);
                await proc.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            catch { }

            var exited = await Task.Run(() => proc.WaitForExit(5000)).ConfigureAwait(false);
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }

        await audioStopTask.ConfigureAwait(false);
        proc?.Dispose();
    }

    private static async Task<bool> RunFfmpegQuietAsync(string args)
    {
        try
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
            await p.WaitForExitAsync().ConfigureAwait(false);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        var pendingProc = _ffmpeg;
        try
        {
            if (!Task.Run(() => StopCurrentSegmentAsync()).Wait(2000))
            {
                try { if (pendingProc != null && !pendingProc.HasExited) pendingProc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch
        {
            try { if (pendingProc != null && !pendingProc.HasExited) pendingProc.Kill(entireProcessTree: true); } catch { }
        }
        _segments.Clear();
    }
}
