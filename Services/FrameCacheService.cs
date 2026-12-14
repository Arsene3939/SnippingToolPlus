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
    private const int BurstFrames = 24;

    private readonly object _lock = new();
    private readonly Dictionary<int, BitmapSource> _cache = new();
    private readonly LinkedList<int> _lru = new();
    private readonly SemaphoreSlim _decodeSem = new(1, 1);

    private string _videoPath = "";
    private VideoInfo? _info;
    private int _previewW;
    private int _previewH;
    private int _lastRequestedFrame = -1;

    public VideoInfo? CurrentInfo => _info;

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
        var json = await stdoutTask;
        var err = await stderrTask;
        await p.WaitForExitAsync();

        if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException($"ffprobe 無法解析影片：{err.Trim()}");

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("format", out var fmt))
        {
            if (fmt.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var dur))
            {
                info.DurationSeconds = dur;
            }
            if (fmt.TryGetProperty("bit_rate", out var brEl) &&
                long.TryParse(brEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var br))
            {
                info.BitrateBps = br;
            }
        }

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

                    double fps = ParseFraction(st.TryGetProperty("avg_frame_rate", out var afr) ? afr.GetString() : null);
                    if (fps <= 0 || fps > 1000)
                        fps = ParseFraction(st.TryGetProperty("r_frame_rate", out var rfr) ? rfr.GetString() : null);
                    info.Fps = fps > 0 ? fps : 60.0;

                    if (st.TryGetProperty("nb_frames", out var nbf) &&
                        int.TryParse(nbf.GetString(), out var total) && total > 0)
                    {
                        info.TotalFrames = total;
                    }
                    else
                    {
                        info.TotalFrames = Math.Max(1, (int)Math.Round(info.DurationSeconds * info.Fps));
                    }
                }
                else if (codecType == "audio")
                {
                    info.HasAudio = true;
                }
            }
        }

        if (info.TotalFrames <= 0) info.TotalFrames = 1;
        return info;
    }

    public void LoadVideo(VideoInfo info)
    {
        Clear();
        _info = info;
        _videoPath = info.FilePath;

        // Cap preview decode resolution to 1920px wide for ultra-fast frame stepping while staying razor-sharp
        int w = Math.Max(16, info.Width);
        int h = Math.Max(16, info.Height);
        if (w > 1920)
        {
            h = (int)Math.Round(h * (1920.0 / w));
            w = 1920;
        }
        _previewW = w & ~1;
        _previewH = h & ~1;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _cache.Clear();
            _lru.Clear();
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

    public async Task<BitmapSource?> GetFrameAsync(int frameIndex, CancellationToken ct = default)
    {
        if (_info == null || string.IsNullOrEmpty(_videoPath) || !File.Exists(_videoPath))
            return null;

        frameIndex = Math.Clamp(frameIndex, 0, Math.Max(0, _info.TotalFrames - 1));
        bool movingBackward = _lastRequestedFrame >= 0 && frameIndex < _lastRequestedFrame;
        _lastRequestedFrame = frameIndex;

        if (TryGetCachedFrame(frameIndex, out var cached))
            return cached;

        bool acquired = false;
        try
        {
            await _decodeSem.WaitAsync(ct);
            acquired = true;

            if (TryGetCachedFrame(frameIndex, out cached))
                return cached;

            // Directional burst pre-caching:
            // Forward stepping/scrubbing caches ahead; backward stepping/scrubbing caches behind!
            int leadBehind = movingBackward ? (BurstFrames - 6) : 4;
            int startFrame = Math.Max(0, frameIndex - leadBehind);
            int count = Math.Min(BurstFrames, _info.TotalFrames - startFrame);
            if (count <= 0) count = 1;

            await DecodeBurstAsync(startFrame, count, ct);

            if (TryGetCachedFrame(frameIndex, out cached))
                return cached;

            if (!ct.IsCancellationRequested)
            {
                await DecodeBurstAsync(frameIndex, 1, ct);
                TryGetCachedFrame(frameIndex, out cached);
            }
            return cached;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (acquired) _decodeSem.Release();
        }
    }

    private async Task DecodeBurstAsync(int startFrame, int count, CancellationToken ct)
    {
        if (_info == null || _previewW <= 0 || _previewH <= 0) return;

        // Accurate seek: fast-seek 1.5s earlier to hit a keyframe, then frame-accurate seek remaining delta
        double targetSec = startFrame / _info.Fps;
        double fastSeek = Math.Max(0, targetSec - 1.5);
        double fineSeek = Math.Max(0, targetSec - fastSeek);

        var fastStr = fastSeek.ToString("F6", CultureInfo.InvariantCulture);
        var fineStr = fineSeek.ToString("F6", CultureInfo.InvariantCulture);

        var args = $"-hide_banner -loglevel error -ss {fastStr} -i \"{_videoPath}\" -ss {fineStr} " +
                   $"-frames:v {count} -vf \"scale={_previewW}:{_previewH}:flags=fast_bilinear\" " +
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
        try
        {
            var stream = p.StandardOutput.BaseStream;
            int stride = _previewW * 4;
            int frameBytes = stride * _previewH;
            var buf = new byte[frameBytes];

            for (int i = 0; i < count; i++)
            {
                if (ct.IsCancellationRequested) break;

                int read = 0;
                while (read < frameBytes)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(read, frameBytes - read), ct);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < frameBytes) break;

                var bmp = BitmapSource.Create(
                    _previewW, _previewH, 96, 96,
                    PixelFormats.Bgra32, null, buf, stride);
                bmp.Freeze();

                PutCache(startFrame + i, bmp);
            }
        }
        finally
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
    }

    private void PutCache(int frameIndex, BitmapSource bmp)
    {
        lock (_lock)
        {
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
        }
    }

    public async Task<List<BitmapSource>> GenerateFilmstripAsync(int thumbCount = 12, int thumbHeight = 52, CancellationToken ct = default)
    {
        var list = new List<BitmapSource>();
        if (_info == null || string.IsNullOrEmpty(_videoPath) || !File.Exists(_videoPath))
            return list;

        int thumbW = Math.Max(32, (int)Math.Round(thumbHeight * (_info.Width / (double)Math.Max(1, _info.Height))));
        thumbW &= ~1;
        thumbHeight &= ~1;

        double fpsFilter = _info.DurationSeconds > 0.1
            ? Math.Max(0.05, thumbCount / _info.DurationSeconds)
            : 1.0;

        var fpsStr = fpsFilter.ToString("F4", CultureInfo.InvariantCulture);
        var args = $"-hide_banner -loglevel error -i \"{_videoPath}\" " +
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
                int n = await stream.ReadAsync(buf.AsMemory(read, frameBytes - read), ct);
                if (n <= 0) break;
                read += n;
            }
            if (read < frameBytes) break;

            var bmp = BitmapSource.Create(thumbW, thumbHeight, 96, 96, PixelFormats.Bgra32, null, buf, stride);
            bmp.Freeze();
            list.Add(bmp);
        }

        try { if (!p.HasExited) p.Kill(); } catch { }
        return list;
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
        Clear();
        _decodeSem.Dispose();
    }
}
