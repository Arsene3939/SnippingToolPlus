using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnippingToolPlus.Models;

namespace SnippingToolPlus.Services;

/// <summary>
/// Provides exact video probing (ffprobe), instant frame-accurate decoding with a byte-budgeted
/// burst LRU cache (making consecutive frame-by-frame stepping instantaneous while keeping memory
/// bounded), and filmstrip thumbnail generation.
/// </summary>
public sealed class FrameCacheService : IDisposable
{
    private const long MaxPreviewCacheBytes = 96L * 1024 * 1024;
    private const long MaxNativeCacheBytes = 64L * 1024 * 1024;
    private const int MaxPreviewEdgePx = 1280;
    private const int BurstFrames = 12;
    private const int PipeChunkBytes = 65536;

    private readonly record struct CachedFrame(BitmapSource Bitmap, long Bytes);

    private readonly object _lock = new();
    private readonly Dictionary<int, CachedFrame> _cache = new();
    private readonly LinkedList<int> _lru = new();
    private readonly Dictionary<int, CachedFrame> _nativeCache = new();
    private readonly LinkedList<int> _nativeLru = new();
    private readonly SemaphoreSlim _decodeSem = new(1, 1);

    private long _previewCacheBytes;
    private long _nativeCacheBytes;
    private string _videoPath = "";
    private VideoInfo? _info;
    private int _previewW;
    private int _previewH;
    private int _lastRequestedFrame = -1;
    private long _videoGeneration;
    private CancellationTokenSource _generationCts = new();
    private int _disposed;

    public VideoInfo? CurrentInfo => _info;
    public bool IsPreviewDownscaled => _info != null && (_info.Width > _previewW || _info.Height > _previewH);

    private static bool ShouldUseHwDecode(VideoInfo info)
    {
        if (!SettingsService.Current.PreferHardwareEncoding || !FfmpegLocator.HasD3d11vaHwaccel)
            return false;
        if ((long)info.Width * info.Height >= 1920L * 1080)
            return true;
        return info.VideoCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase)
            || info.VideoCodec.Equals("av1", StringComparison.OrdinalIgnoreCase)
            || info.VideoCodec.Equals("vp9", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<VideoInfo> ProbeAsync(string path)
    {
        FfmpegLocator.Initialize();
        var info = new VideoInfo
        {
            FilePath = path,
            FileSizeBytes = File.Exists(path) ? new FileInfo(path).Length : 0
        };

        // Fast probe first (64 KB / 100 ms); fall back to default probe only if metadata or duration is incomplete.
        var (exitCode, json, err) = await RunFfprobeAsync(path, fast: true).ConfigureAwait(false);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(json) || !TryPopulateProbeInfo(json, info) || info.DurationSeconds <= 0)
        {
            info.Width = 0;
            info.Height = 0;
            info.DurationSeconds = 0;
            info.TotalFrames = 0;
            info.HasAudio = false;
            (exitCode, json, err) = await RunFfprobeAsync(path, fast: false).ConfigureAwait(false);
            if (exitCode != 0 || string.IsNullOrWhiteSpace(json))
                throw new InvalidOperationException($"ffprobe 無法解析影片：{err.Trim()}");
            if (!TryPopulateProbeInfo(json, info))
                throw new InvalidOperationException("檔案不包含有效的視訊串流。");
        }

        if (info.TotalFrames <= 0) info.TotalFrames = 1;
        if (info.DurationSeconds <= 0) info.DurationSeconds = info.TotalFrames / Math.Max(1.0, info.Fps);
        return info;
    }

    private static async Task<(int ExitCode, string Json, string Err)> RunFfprobeAsync(string path, bool fast)
    {
        string fastFlags = fast ? "-probesize 65536 -analyzeduration 100000 " : "";
        var args = $"-v error {fastFlags}-print_format json -show_format -show_streams \"{path}\"";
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
        return (p.ExitCode, json, err);
    }

    private static bool TryPopulateProbeInfo(string json, VideoInfo info)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return false;
        }
        using var _ = doc;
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

        return info.Width > 0 && info.Height > 0;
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
        // Cap preview decode longest edge to 1280px for low memory and fast scrubbing;
        // zoomed inspection uses GetNativeFrameAsync at full resolution.
        int w = Math.Max(16, info.Width);
        int h = Math.Max(16, info.Height);
        if (w > MaxPreviewEdgePx || h > MaxPreviewEdgePx)
        {
            double scale = Math.Min((double)MaxPreviewEdgePx / w, (double)MaxPreviewEdgePx / h);
            w = (int)Math.Round(w * scale);
            h = (int)Math.Round(h * scale);
        }
        int previewW = Math.Max(2, w & ~1);
        int previewH = Math.Max(2, h & ~1);

        CancellationTokenSource oldGenCts;
        lock (_lock)
        {
            _videoGeneration++;
            oldGenCts = _generationCts;
            _generationCts = new CancellationTokenSource();
            ClearCachesLocked();
            _info = info;
            _videoPath = info.FilePath;
            _previewW = previewW;
            _previewH = previewH;
        }
        try { oldGenCts.Cancel(); } catch { }
        _lastRequestedFrame = -1;
    }

    public void Clear()
    {
        CancellationTokenSource oldGenCts;
        lock (_lock)
        {
            _videoGeneration++;
            oldGenCts = _generationCts;
            _generationCts = new CancellationTokenSource();
            ClearCachesLocked();
        }
        try { oldGenCts.Cancel(); } catch { }
    }

    private void ClearCachesLocked()
    {
        long removed = _previewCacheBytes + _nativeCacheBytes;
        _cache.Clear();
        _lru.Clear();
        _previewCacheBytes = 0;
        _nativeCache.Clear();
        _nativeLru.Clear();
        _nativeCacheBytes = 0;
        if (removed > 0)
            GC.RemoveMemoryPressure(removed);
    }

    public bool TryGetCachedFrame(int frameIndex, out BitmapSource? bmp)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(frameIndex, out var entry))
            {
                _lru.Remove(frameIndex);
                _lru.AddFirst(frameIndex);
                bmp = entry.Bitmap;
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
            if (_nativeCache.TryGetValue(frameIndex, out var entry))
            {
                _nativeLru.Remove(frameIndex);
                _nativeLru.AddFirst(frameIndex);
                bmp = entry.Bitmap;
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
            return await GetFrameAsync(frameIndex, ct, singleFrame: true).ConfigureAwait(false);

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

            async Task<BitmapSource?> RunNativeDecodePassAsync(bool useHw)
            {
                string hwArg = useHw ? "-hwaccel d3d11va " : "";
                var args = $"-hide_banner -loglevel error {hwArg}-noautorotate -ss {fastStr} -i \"{videoPath}\" -ss {fineStr} " +
                           $"-frames:v 1 -f rawvideo -pix_fmt bgr24 -";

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
                    int stride = nativeW * 3;
                    long frameBytesLong = (long)stride * nativeH;
                    if (frameBytesLong <= 0 || frameBytesLong > int.MaxValue)
                        return null;
                    int frameBytes = (int)frameBytesLong;

                    IntPtr nativeBuf = AllocNativeBuffer(frameBytes);
                    byte[] chunk = ArrayPool<byte>.Shared.Rent(PipeChunkBytes);
                    try
                    {
                        if (!await ReadExactToNativeAsync(stream, nativeBuf, frameBytes, chunk, ct).ConfigureAwait(false) || ct.IsCancellationRequested)
                            return null;

                        var bmp = BitmapSource.Create(
                            nativeW, nativeH, 96, 96,
                            PixelFormats.Bgr24, null, nativeBuf, frameBytes, stride);
                        bmp.Freeze();

                        return PutNativeCache(gen, videoPath, frameIndex, bmp, frameBytes) ? bmp : null;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(chunk);
                        FreeNativeBuffer(nativeBuf);
                    }
                }
                finally
                {
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                }
            }

            bool tryHw = ShouldUseHwDecode(info);
            var decoded = await RunNativeDecodePassAsync(tryHw).ConfigureAwait(false);
            if (decoded == null && tryHw && !ct.IsCancellationRequested)
            {
                bool sameGen;
                lock (_lock) { sameGen = _videoGeneration == gen; }
                if (sameGen)
                    decoded = await RunNativeDecodePassAsync(false).ConfigureAwait(false);
            }
            return decoded;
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

    private bool PutNativeCache(long expectedGen, string expectedVideoPath, int frameIndex, BitmapSource bmp, long frameBytes)
    {
        long addedPressure = 0;
        long removedPressure = 0;
        bool stored = false;

        lock (_lock)
        {
            if (_videoGeneration != expectedGen ||
                !string.Equals(_videoPath, expectedVideoPath, StringComparison.OrdinalIgnoreCase))
                return false;

            if (_nativeCache.TryGetValue(frameIndex, out var existing))
            {
                _nativeLru.Remove(frameIndex);
                _nativeCacheBytes -= existing.Bytes;
                removedPressure += existing.Bytes;
            }

            _nativeCache[frameIndex] = new CachedFrame(bmp, frameBytes);
            _nativeLru.AddFirst(frameIndex);
            _nativeCacheBytes += frameBytes;
            addedPressure += frameBytes;
            stored = true;

            while (_nativeLru.Count > 1 && _nativeCacheBytes > MaxNativeCacheBytes)
            {
                var oldest = _nativeLru.Last!.Value;
                _nativeLru.RemoveLast();
                if (_nativeCache.Remove(oldest, out var evicted))
                {
                    _nativeCacheBytes -= evicted.Bytes;
                    removedPressure += evicted.Bytes;
                }
            }

            if (addedPressure > 0) GC.AddMemoryPressure(addedPressure);
            if (removedPressure > 0) GC.RemoveMemoryPressure(removedPressure);
        }

        return stored;
    }

    public async Task<BitmapSource?> GetFrameAsync(int frameIndex, CancellationToken ct = default, bool singleFrame = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;

        VideoInfo? info;
        string videoPath;
        int previewW;
        int previewH;
        long gen;
        CancellationToken genCt;
        lock (_lock)
        {
            info = _info;
            videoPath = _videoPath;
            previewW = _previewW;
            previewH = _previewH;
            gen = _videoGeneration;
            genCt = _generationCts.Token;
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

            double fps = info.Fps > 0 ? info.Fps : 30.0;
            bool needsScale = info.Width != previewW || info.Height != previewH;
            bool useHwDecode = ShouldUseHwDecode(info);

            if (singleFrame)
            {
                await DecodeBurstAsync(videoPath, fps, previewW, previewH, needsScale, useHwDecode, gen, frameIndex, 1, frameIndex, null, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (_videoGeneration != gen)
                        return null;
                }
                TryGetCachedFrame(frameIndex, out cached);
                return cached;
            }

            // Directional burst pre-caching:
            // Forward stepping caches ahead; backward stepping caches behind.
            int leadBehind = movingBackward ? (BurstFrames - 3) : 2;
            int startFrame = Math.Max(0, frameIndex - leadBehind);
            int count = Math.Min(BurstFrames, info.TotalFrames - startFrame);
            if (count <= 0) count = 1;

            if (count == 1)
            {
                await DecodeBurstAsync(videoPath, fps, previewW, previewH, needsScale, useHwDecode, gen, startFrame, 1, frameIndex, null, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (_videoGeneration != gen)
                        return null;
                }
                TryGetCachedFrame(frameIndex, out cached);
                return cached;
            }

            // Early-return the requested target frame as soon as it decodes while finishing the rest of the burst in background.
            // Use generation-scoped genCt (not caller ct) so rapid step cancellations do not kill or fault the in-flight burst.
            var targetTcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            acquired = false; // Ownership transferred to background burst task
            _ = Task.Run(async () =>
            {
                try
                {
                    await DecodeBurstAsync(videoPath, fps, previewW, previewH, needsScale, useHwDecode, gen, startFrame, count, frameIndex, targetTcs, genCt).ConfigureAwait(false);
                }
                catch
                {
                    targetTcs.TrySetResult(null);
                }
                finally
                {
                    targetTcs.TrySetResult(null);
                    try { _decodeSem.Release(); } catch (ObjectDisposedException) { }
                }
            });

            BitmapSource? earlyBmp;
            using (ct.Register(() => targetTcs.TrySetCanceled(ct)))
            {
                earlyBmp = await targetTcs.Task.ConfigureAwait(false);
            }

            if (earlyBmp != null)
                return earlyBmp;

            if (TryGetCachedFrame(frameIndex, out cached))
                return cached;

            // Fallback: if burst ended short (e.g., VFR or near EOF), decode the single exact frame directly.
            if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                await _decodeSem.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;
                lock (_lock)
                {
                    if (_videoGeneration != gen)
                        return null;
                }
                if (TryGetCachedFrame(frameIndex, out cached))
                    return cached;

                await DecodeBurstAsync(videoPath, fps, previewW, previewH, needsScale, useHwDecode, gen, frameIndex, 1, frameIndex, null, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (_videoGeneration != gen)
                        return null;
                }
                if (TryGetCachedFrame(frameIndex, out cached))
                    return cached;
            }

            return null;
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
        string videoPath, double fps, int previewW, int previewH, bool needsScale, bool useHwDecode, long expectedGen,
        int startFrame, int count, int targetFrame, TaskCompletionSource<BitmapSource?>? targetTcs, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(videoPath) || previewW <= 0 || previewH <= 0)
        {
            targetTcs?.TrySetResult(null);
            return;
        }

        // Accurate seek: fast-seek 1.5s earlier to hit a keyframe, then frame-accurate seek remaining delta
        double targetSec = startFrame / fps;
        double fastSeek = Math.Max(0, targetSec - 1.5);
        double fineSeek = Math.Max(0, targetSec - fastSeek);

        var fastStr = fastSeek.ToString("F6", CultureInfo.InvariantCulture);
        var fineStr = fineSeek.ToString("F6", CultureInfo.InvariantCulture);
        string scaleArg = needsScale ? $"-vf \"scale={previewW}:{previewH}:flags=fast_bilinear\" " : "";

        async Task<int> RunBurstPassAsync(bool tryHw)
        {
            string hwArg = tryHw ? "-hwaccel d3d11va " : "";
            var args = $"-hide_banner -loglevel error {hwArg}-ss {fastStr} -i \"{videoPath}\" -ss {fineStr} " +
                       $"-frames:v {count} {scaleArg}" +
                       $"-f rawvideo -pix_fmt bgr24 -";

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
            int decodedCount = 0;
            try
            {
                var stream = p.StandardOutput.BaseStream;
                int stride = previewW * 3;
                long frameBytesLong = (long)stride * previewH;
                if (frameBytesLong <= 0 || frameBytesLong > int.MaxValue)
                    return 0;
                int frameBytes = (int)frameBytesLong;

                IntPtr nativeBuf = AllocNativeBuffer(frameBytes);
                byte[] chunk = ArrayPool<byte>.Shared.Rent(PipeChunkBytes);
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (ct.IsCancellationRequested) break;

                        if (!await ReadExactToNativeAsync(stream, nativeBuf, frameBytes, chunk, ct).ConfigureAwait(false))
                            break;

                        var bmp = BitmapSource.Create(
                            previewW, previewH, 96, 96,
                            PixelFormats.Bgr24, null, nativeBuf, frameBytes, stride);
                        bmp.Freeze();

                        int decodedIndex = startFrame + i;
                        if (!PutCache(expectedGen, decodedIndex, bmp, frameBytes))
                            break;

                        decodedCount++;
                        if (targetTcs != null && decodedIndex == targetFrame)
                            targetTcs.TrySetResult(bmp);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                    FreeNativeBuffer(nativeBuf);
                }
            }
            finally
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            }
            return decodedCount;
        }

        try
        {
            int decoded = await RunBurstPassAsync(useHwDecode).ConfigureAwait(false);
            if (decoded == 0 && useHwDecode && !ct.IsCancellationRequested)
            {
                bool sameGen;
                lock (_lock) { sameGen = _videoGeneration == expectedGen; }
                if (sameGen)
                    await RunBurstPassAsync(false).ConfigureAwait(false);
            }
        }
        finally
        {
            targetTcs?.TrySetResult(null);
        }
    }

    private bool PutCache(long expectedGen, int frameIndex, BitmapSource bmp, long frameBytes)
    {
        long addedPressure = 0;
        long removedPressure = 0;
        bool stored = false;

        lock (_lock)
        {
            if (_videoGeneration != expectedGen)
                return false;

            if (_cache.TryGetValue(frameIndex, out var existing))
            {
                _lru.Remove(frameIndex);
                _previewCacheBytes -= existing.Bytes;
                removedPressure += existing.Bytes;
            }

            _cache[frameIndex] = new CachedFrame(bmp, frameBytes);
            _lru.AddFirst(frameIndex);
            _previewCacheBytes += frameBytes;
            addedPressure += frameBytes;
            stored = true;

            while (_lru.Count > 1 && _previewCacheBytes > MaxPreviewCacheBytes)
            {
                var oldest = _lru.Last!.Value;
                _lru.RemoveLast();
                if (_cache.Remove(oldest, out var evicted))
                {
                    _previewCacheBytes -= evicted.Bytes;
                    removedPressure += evicted.Bytes;
                }
            }

            if (addedPressure > 0) GC.AddMemoryPressure(addedPressure);
            if (removedPressure > 0) GC.RemoveMemoryPressure(removedPressure);
        }

        return stored;
    }

    private static unsafe IntPtr AllocNativeBuffer(int bytes) =>
        (IntPtr)NativeMemory.Alloc((nuint)bytes);

    private static unsafe void FreeNativeBuffer(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
            NativeMemory.Free((void*)ptr);
    }

    private static async Task<bool> ReadExactToNativeAsync(Stream stream, IntPtr dest, int totalBytes, byte[] chunk, CancellationToken ct)
    {
        int read = 0;
        while (read < totalBytes)
        {
            int toRead = Math.Min(chunk.Length, totalBytes - read);
            int n = await stream.ReadAsync(chunk.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            Marshal.Copy(chunk, 0, dest + read, n);
            read += n;
        }
        return true;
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

        bool tryHwFilmstrip = ShouldUseHwDecode(info);

        async Task<List<BitmapSource>> RunFilmstripPassAsync(bool keyFramesOnly, bool tryHw)
        {
            var passList = new List<BitmapSource>(thumbCount);
            string hwArg = tryHw ? "-hwaccel d3d11va " : "";
            string preInput = keyFramesOnly ? "-skip_frame nokey " : "";
            var args = $"-hide_banner -loglevel error {hwArg}{preInput}-i \"{videoPath}\" " +
                       $"-vf \"fps={fpsStr},scale={thumbW}:{thumbHeight}:flags=fast_bilinear\" " +
                       $"-frames:v {thumbCount} -f rawvideo -pix_fmt bgr24 -";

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
            int stride = thumbW * 3;
            int frameBytes = stride * thumbHeight;
            var buf = ArrayPool<byte>.Shared.Rent(frameBytes);
            try
            {
                var stream = p.StandardOutput.BaseStream;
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

                    var bmp = BitmapSource.Create(thumbW, thumbHeight, 96, 96, PixelFormats.Bgr24, null, buf, stride);
                    bmp.Freeze();
                    passList.Add(bmp);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            }
            return passList;
        }

        if (info.DurationSeconds > 3.0)
        {
            list = await RunFilmstripPassAsync(keyFramesOnly: true, tryHw: tryHwFilmstrip).ConfigureAwait(false);
            if (list.Count == 0 && tryHwFilmstrip && !ct.IsCancellationRequested)
            {
                tryHwFilmstrip = false;
                list = await RunFilmstripPassAsync(keyFramesOnly: true, tryHw: false).ConfigureAwait(false);
            }
            if (list.Count >= Math.Min(2, thumbCount) || ct.IsCancellationRequested)
                return list;
        }

        list = await RunFilmstripPassAsync(keyFramesOnly: false, tryHw: tryHwFilmstrip).ConfigureAwait(false);
        if (list.Count == 0 && tryHwFilmstrip && !ct.IsCancellationRequested)
        {
            list = await RunFilmstripPassAsync(keyFramesOnly: false, tryHw: false).ConfigureAwait(false);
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
