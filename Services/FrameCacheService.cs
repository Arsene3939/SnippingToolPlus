using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnippingToolPlus.Models;

namespace SnippingToolPlus.Services;

/// <summary>
/// Provides exact video probing (ffprobe), instant frame-accurate decoding with a burst LRU cache
/// (making consecutive frame-by-frame stepping instantaneous), and filmstrip thumbnail generation.
/// </summary>
public sealed class FrameCacheService : IDisposable
{
    private const int MaxCachedFrames = 120;
    private const int MaxNativeCachedFrames = 6;
    private const int BurstFrames = 24;

    private readonly object _lock = new();
    private readonly Dictionary<int, BitmapSource> _cache = new();
    private readonly LinkedList<int> _lru = new();
    private readonly Dictionary<int, BitmapSource> _nativeCache = new();
    private readonly LinkedList<int> _nativeLru = new();
    private readonly SemaphoreSlim _decodeSem = new(1, 1);

    private string _videoPath = "";
    private VideoInfo? _info;
    private int _previewW;
    private int _previewH;
    private int _lastRequestedFrame = -1;
    private long _videoGeneration;
    private int _disposed;

    public VideoInfo? CurrentInfo => _info;
    public bool IsPreviewDownscaled => _info != null && (_info.Width > _previewW || _info.Height > _previewH);

    public static async Task<VideoInfo> ProbeAsync(string path)
    {
        FfmpegLocator.Initialize();
        var info = new VideoInfo
        {
            FilePath = path,
            FileSizeBytes = File.Exists(path) ? new FileInfo(path).Length : 0
        };

        var args = $"-v error -print_format json -show_format -show_streams \"{path}\"";
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = FfmpegLocator.FfprobePath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        p.Start();
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        var json = await stdoutTask.ConfigureAwait(false);
        var err = await stderrTask.ConfigureAwait(false);
        await p.WaitForExitAsync().ConfigureAwait(false);

        if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException($"ffprobe 無法解析影片：{err.Trim()}");

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("format", out var fmt))
        {
            if (fmt.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var dur) &&
                double.IsFinite(dur) && dur > 0)
            {
                info.DurationSeconds = dur;
            }
            if (fmt.TryGetProperty("bit_rate", out var brEl) &&
                long.TryParse(brEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var br))
            {
                info.BitrateBps = br;
            }
        }

        int parsedNbFrames = 0;
        double streamDuration = 0;

        if (doc.RootElement.TryGetProperty("streams", out var streams))
        {
            foreach (var st in streams.EnumerateArray())
            {
                var codecType = st.TryGetProperty("codec_type", out var ct) ? ct.GetString() : "";
                if (codecType == "video" && info.Width == 0)
                {
                    if (st.TryGetProperty("width", out var w)) info.Width = w.GetInt32();
                    if (st.TryGetProperty("height", out var h)) info.Height = h.GetInt32();
                    if (st.TryGetProperty("codec_name", out var cn)) info.VideoCodec = cn.GetString() ?? "h264";

                    if (st.TryGetProperty("duration", out var sdEl) &&
                        double.TryParse(sdEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var sd) &&
                        double.IsFinite(sd) && sd > 0)
                    {
                        streamDuration = sd;
                    }
                    else if (st.TryGetProperty("tags", out var tags) &&
                             TryParseDurationTag(tags, out var tagDur))
                    {
                        streamDuration = tagDur;
                    }

                    if (st.TryGetProperty("nb_frames", out var nbf) &&
                        int.TryParse(nbf.GetString(), out var total) && total > 0)
                    {
                        parsedNbFrames = total;
                    }

                    double avgFps = ParseFraction(st.TryGetProperty("avg_frame_rate", out var afr) ? afr.GetString() : null);
                    double realFps = ParseFraction(st.TryGetProperty("r_frame_rate", out var rfr) ? rfr.GetString() : null);

                    double fps = (avgFps > 0 && avgFps <= 240) ? avgFps
                               : (realFps > 0 && realFps <= 240) ? realFps
                               : 0;

                    if (info.DurationSeconds <= 0 && streamDuration > 0)
                        info.DurationSeconds = streamDuration;

                    if (fps <= 0 && parsedNbFrames > 0 && info.DurationSeconds > 0)
                    {
                        double derived = parsedNbFrames / info.DurationSeconds;
                        if (derived > 0 && derived <= 240) fps = derived;
                    }

                    info.Fps = fps > 0 ? fps : 30.0;

                    if (info.DurationSeconds <= 0 && parsedNbFrames > 0)
                        info.DurationSeconds = parsedNbFrames / info.Fps;

                    info.TotalFrames = parsedNbFrames > 0
                        ? parsedNbFrames
                        : Math.Max(1, (int)Math.Round(info.DurationSeconds * info.Fps));
                }
                else if (codecType == "audio")
                {
                    info.HasAudio = true;
                }
            }
        }

        if (info.Width <= 0 || info.Height <= 0)
            throw new InvalidOperationException("檔案不包含有效的視訊串流。");

        if (info.TotalFrames <= 0) info.TotalFrames = 1;
        if (info.DurationSeconds <= 0) info.DurationSeconds = info.TotalFrames / Math.Max(1.0, info.Fps);
        return info;
    }

    private static bool TryParseDurationTag(JsonElement tags, out double seconds)
    {
        seconds = 0;
        foreach (var prop in tags.EnumerateObject())
        {
            if (prop.Name.Equals("DURATION", StringComparison.OrdinalIgnoreCase) ||
                prop.Name.StartsWith("DURATION-", StringComparison.OrdinalIgnoreCase))
            {
                var raw = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(raw) && TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var ts) && ts.TotalSeconds > 0)
                {
                    seconds = ts.TotalSeconds;
                    return true;
                }
            }
        }
        return false;
    }

    public void LoadVideo(VideoInfo info)
    {
        // Cap preview decode resolution to 1920px wide for ultra-fast frame stepping while staying razor-sharp
        int w = Math.Max(16, info.Width);
        int h = Math.Max(16, info.Height);
        if (w > 1920)
        {
            h = (int)Math.Round(h * (1920.0 / w));
            w = 1920;
        }
        int previewW = Math.Max(2, w & ~1);
        int previewH = Math.Max(2, h & ~1);

        lock (_lock)
        {
            _videoGeneration++;
            _cache.Clear();
            _lru.Clear();
            _nativeCache.Clear();
            _nativeLru.Clear();
            _info = info;
            _videoPath = info.FilePath;
            _previewW = previewW;
            _previewH = previewH;
        }
        _lastRequestedFrame = -1;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _videoGeneration++;
            _cache.Clear();
            _lru.Clear();
            _nativeCache.Clear();
            _nativeLru.Clear();
        }
    }

    public bool TryGetCachedFrame(int frameIndex, out BitmapSource? bmp)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(frameIndex, out bmp))
            {
                _lru.Remove(frameIndex);
                _lru.AddFirst(frameIndex);
                return true;
            }
        }
        bmp = null;
        return false;
    }

    public bool TryGetNativeCachedFrame(int frameIndex, out BitmapSource? bmp)
    {
        lock (_lock)
        {
            if (_nativeCache.TryGetValue(frameIndex, out bmp))
            {
                _nativeLru.Remove(frameIndex);
                _nativeLru.AddFirst(frameIndex);
                return true;
            }
        }
        bmp = null;
        return false;
    }

    /// <summary>
    /// Decodes a single frame at full native source resolution (no downscale) for crisp zoomed preview.
    /// Falls back to the regular preview cache when the source video is already at native resolution.
    /// </summary>
    public async Task<BitmapSource?> GetNativeFrameAsync(int frameIndex, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;

        VideoInfo? info;
        string videoPath;
        long gen;
        bool isDownscaled;
        lock (_lock)
        {
            info = _info;
            videoPath = _videoPath;
            gen = _videoGeneration;
            isDownscaled = info != null && (info.Width > _previewW || info.Height > _previewH);
        }

        if (info == null || string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
            return null;

        frameIndex = Math.Clamp(frameIndex, 0, Math.Max(0, info.TotalFrames - 1));
        if (!isDownscaled)
            return await GetFrameAsync(frameIndex, ct).ConfigureAwait(false);

        if (TryGetNativeCachedFrame(frameIndex, out var cached))
            return cached;

        int nativeW = Math.Max(2, info.Width);
        int nativeH = Math.Max(2, info.Height);
        double fps = info.Fps > 0 ? info.Fps : 30.0;

        bool acquired = false;
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return null;
            await _decodeSem.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            lock (_lock)
            {
                if (_videoGeneration != gen || !string.Equals(_videoPath, videoPath, StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            if (TryGetNativeCachedFrame(frameIndex, out cached))
                return cached;

            double targetSec = frameIndex / fps;
            double fastSeek = Math.Max(0.0, targetSec - 1.5);
            double fineSeek = Math.Max(0.0, targetSec - fastSeek);

            var fastStr = fastSeek.ToString("F6", CultureInfo.InvariantCulture);
            var fineStr = fineSeek.ToString("F6", CultureInfo.InvariantCulture);
            var args = $"-hide_banner -loglevel error -ss {fastStr} -i \"{videoPath}\" -ss {fineStr} " +
                       $"-frames:v 1 -vf \"scale={nativeW}:{nativeH}:flags=lanczos\" -f rawvideo -pix_fmt bgra -";

            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = FfmpegLocator.FfmpegPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };

            p.ErrorDataReceived += (_, _) => { };
            p.Start();
            p.BeginErrorReadLine();
            using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
            try
            {
                var stream = p.StandardOutput.BaseStream;
                int stride = nativeW * 4;
                int frameBytes = stride * nativeH;
                var buf = new byte[frameBytes];
                int read = 0;
                while (read < frameBytes)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(read, frameBytes - read), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < frameBytes || ct.IsCancellationRequested)
                    return null;

                var bmp = BitmapSource.Create(
                    nativeW, nativeH, 96, 96,
                    PixelFormats.Bgra32, null, buf, stride);
                bmp.Freeze();

                return PutNativeCache(gen, videoPath, frameIndex, bmp) ? bmp : null;
            }
            finally
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                try { _decodeSem.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private bool PutNativeCache(long expectedGen, string expectedVideoPath, int frameIndex, BitmapSource bmp)
    {
        lock (_lock)
        {
            if (_videoGeneration != expectedGen ||
                !string.Equals(_videoPath, expectedVideoPath, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_nativeCache.ContainsKey(frameIndex))
                _nativeLru.Remove(frameIndex);

            _nativeCache[frameIndex] = bmp;
            _nativeLru.AddFirst(frameIndex);

            while (_nativeLru.Count > MaxNativeCachedFrames)
            {
                var oldest = _nativeLru.Last!.Value;
                _nativeLru.RemoveLast();
                _nativeCache.Remove(oldest);
            }
            return true;
        }
    }

    public async Task<BitmapSource?> GetFrameAsync(int frameIndex, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;

        VideoInfo? info;
        string videoPath;
        int previewW;
        int previewH;
        long gen;
        lock (_lock)
        {
            info = _info;
            videoPath = _videoPath;
            previewW = _previewW;
            previewH = _previewH;
            gen = _videoGeneration;
        }

        if (info == null || string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
            return null;

        frameIndex = Math.Clamp(frameIndex, 0, Math.Max(0, info.TotalFrames - 1));
        bool movingBackward = _lastRequestedFrame >= 0 && frameIndex < _lastRequestedFrame;
        _lastRequestedFrame = frameIndex;

        if (TryGetCachedFrame(frameIndex, out var cached))
            return cached;

        bool acquired = false;
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return null;
            await _decodeSem.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            lock (_lock)
            {
                if (_videoGeneration != gen)
                    return null;
            }

            if (TryGetCachedFrame(frameIndex, out cached))
                return cached;

            // Directional burst pre-caching:
            // Forward stepping/scrubbing caches ahead; backward stepping/scrubbing caches behind!
            int leadBehind = movingBackward ? (BurstFrames - 6) : 4;
            int startFrame = Math.Max(0, frameIndex - leadBehind);
            int count = Math.Min(BurstFrames, info.TotalFrames - startFrame);
            if (count <= 0) count = 1;

            await DecodeBurstAsync(videoPath, info.Fps > 0 ? info.Fps : 30.0, previewW, previewH, gen, startFrame, count, ct).ConfigureAwait(false);

            lock (_lock)
            {
                if (_videoGeneration != gen)
                    return null;
            }

            if (TryGetCachedFrame(frameIndex, out cached))
                return cached;

            if (!ct.IsCancellationRequested)
            {
                await DecodeBurstAsync(videoPath, info.Fps > 0 ? info.Fps : 30.0, previewW, previewH, gen, frameIndex, 1, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (_videoGeneration != gen)
                        return null;
                }
                TryGetCachedFrame(frameIndex, out cached);
            }
            return cached;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                try { _decodeSem.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task DecodeBurstAsync(
        string videoPath, double fps, int previewW, int previewH, long expectedGen,
        int startFrame, int count, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(videoPath) || previewW <= 0 || previewH <= 0) return;

        // Accurate seek: fast-seek 1.5s earlier to hit a keyframe, then frame-accurate seek remaining delta
        double targetSec = startFrame / fps;
        double fastSeek = Math.Max(0, targetSec - 1.5);
        double fineSeek = Math.Max(0, targetSec - fastSeek);

        var fastStr = fastSeek.ToString("F6", CultureInfo.InvariantCulture);
        var fineStr = fineSeek.ToString("F6", CultureInfo.InvariantCulture);

        var args = $"-hide_banner -loglevel error -ss {fastStr} -i \"{videoPath}\" -ss {fineStr} " +
                   $"-frames:v {count} -vf \"scale={previewW}:{previewH}:flags=fast_bilinear\" " +
                   $"-f rawvideo -pix_fmt bgra -";

        using var p = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = FfmpegLocator.FfmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        p.ErrorDataReceived += (_, _) => { };
        p.Start();
        p.BeginErrorReadLine();
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
        try
        {
            var stream = p.StandardOutput.BaseStream;
            int stride = previewW * 4;
            int frameBytes = stride * previewH;
            var buf = new byte[frameBytes];

            for (int i = 0; i < count; i++)
            {
                if (ct.IsCancellationRequested) break;

                int read = 0;
                while (read < frameBytes)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(read, frameBytes - read), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < frameBytes) break;

                var bmp = BitmapSource.Create(
                    previewW, previewH, 96, 96,
                    PixelFormats.Bgra32, null, buf, stride);
                bmp.Freeze();

                if (!PutCache(expectedGen, startFrame + i, bmp))
                    break;
            }
        }
        finally
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
    }

    private bool PutCache(long expectedGen, int frameIndex, BitmapSource bmp)
    {
        lock (_lock)
        {
            if (_videoGeneration != expectedGen)
                return false;
            if (_cache.ContainsKey(frameIndex))
            {
                _lru.Remove(frameIndex);
            }
            _cache[frameIndex] = bmp;
            _lru.AddFirst(frameIndex);

            while (_lru.Count > MaxCachedFrames)
            {
                var oldest = _lru.Last!.Value;
                _lru.RemoveLast();
                _cache.Remove(oldest);
            }
            return true;
        }
    }

    public async Task<List<BitmapSource>> GenerateFilmstripAsync(int thumbCount = 12, int thumbHeight = 52, CancellationToken ct = default)
    {
        var list = new List<BitmapSource>();
        VideoInfo? info;
        string videoPath;
        lock (_lock)
        {
            info = _info;
            videoPath = _videoPath;
        }

        if (info == null || string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
            return list;

        int thumbW = Math.Max(32, (int)Math.Round(thumbHeight * (info.Width / (double)Math.Max(1, info.Height))));
        thumbW &= ~1;
        thumbHeight &= ~1;

        double fpsFilter = info.DurationSeconds > 0.1
            ? Math.Max(0.05, thumbCount / info.DurationSeconds)
            : 1.0;

        var fpsStr = fpsFilter.ToString("F4", CultureInfo.InvariantCulture);
        var args = $"-hide_banner -loglevel error -i \"{videoPath}\" " +
                   $"-vf \"fps={fpsStr},scale={thumbW}:{thumbHeight}:flags=fast_bilinear\" " +
                   $"-frames:v {thumbCount} -f rawvideo -pix_fmt bgra -";

        using var p = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = FfmpegLocator.FfmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        p.ErrorDataReceived += (_, _) => { };
        p.Start();
        p.BeginErrorReadLine();
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
        try
        {
            var stream = p.StandardOutput.BaseStream;
            int stride = thumbW * 4;
            int frameBytes = stride * thumbHeight;
            var buf = new byte[frameBytes];

            for (int i = 0; i < thumbCount; i++)
            {
                if (ct.IsCancellationRequested) break;
                int read = 0;
                while (read < frameBytes)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(read, frameBytes - read), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < frameBytes) break;

                var bmp = BitmapSource.Create(thumbW, thumbHeight, 96, 96, PixelFormats.Bgra32, null, buf, stride);
                bmp.Freeze();
                list.Add(bmp);
            }
        }
        finally
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
        return list;
    }

    /// <summary>
    /// Extracts a single pixel-accurate frame at full native resolution to PNG or JPEG using FFmpeg.
    /// </summary>
    public static async Task<bool> ExtractFullResFrameAsync(
        string videoPath,
        double targetSeconds,
        string outputPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(videoPath) || string.IsNullOrWhiteSpace(outputPath) || !File.Exists(videoPath))
            return false;

        FfmpegLocator.Initialize();
        var outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        double safeSec = Math.Max(0.0, targetSeconds);
        double fastSeek = Math.Max(0.0, safeSec - 1.5);
        double fineSeek = Math.Max(0.0, safeSec - fastSeek);

        var fastStr = fastSeek.ToString("F6", CultureInfo.InvariantCulture);
        var fineStr = fineSeek.ToString("F6", CultureInfo.InvariantCulture);

        var ext = Path.GetExtension(outputPath).ToLowerInvariant();
        string tempExt = ext is ".jpg" or ".jpeg" ? ".jpg" : ".png";
        string qualityArgs = tempExt == ".jpg" ? "-q:v 2 " : "";
        string tempDir = string.IsNullOrEmpty(outDir) ? SettingsService.TempRecordingsDir : outDir;
        Directory.CreateDirectory(tempDir);
        string tempPath = Path.Combine(tempDir, $".tmp_frame_{Guid.NewGuid():N}{tempExt}");

        try
        {
            var args = $"-y -hide_banner -loglevel error -ss {fastStr} -i \"{videoPath}\" -ss {fineStr} " +
                       $"-frames:v 1 -update 1 {qualityArgs}\"{tempPath}\"";

            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = FfmpegLocator.FfmpegPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = false,
                    RedirectStandardError = true
                }
            };
            p.ErrorDataReceived += (_, _) => { };
            p.Start();
            p.BeginErrorReadLine();

            using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
            await p.WaitForExitAsync(ct).ConfigureAwait(false);

            if (p.ExitCode == 0 && File.Exists(tempPath) && new FileInfo(tempPath).Length > 0)
            {
                File.Move(tempPath, outputPath, overwrite: true);
                return true;
            }
            return false;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static double ParseFraction(string? frac)
    {
        if (string.IsNullOrWhiteSpace(frac)) return 0;
        var parts = frac.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            return num / den;
        }
        return double.TryParse(frac, NumberStyles.Any, CultureInfo.InvariantCulture, out var val) ? val : 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Clear();
        if (_decodeSem.Wait(0))
        {
            try { _decodeSem.Release(); } catch { }
            try { _decodeSem.Dispose(); } catch { }
        }
    }
}
