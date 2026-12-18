using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using SnippingToolPlus.Models;

namespace SnippingToolPlus.Services;

public record ExportResult(bool Success, string OutputPath, long OutputBytes, string Message);

/// <summary>
/// Handles frame-accurate trimming (filter-graph trim/atrim BEFORE speed scaling),
/// custom playback speed (video setpts + pitch-preserving chained atempo),
/// 60fps preservation, and guaranteed strict Max File Size targeting (20MB / 50MB / 95MB / custom MB) via 2-pass encoding.
/// </summary>
public static class VideoExportService
{
    public const double MinSpeed = 0.1;
    public const double MaxSpeed = 100.0;

    public static (double estimatedDurationSec, int estimatedVideoKbps, int estimatedAudioKbps) EstimateOutput(
        double trimDurationSec, double speed, double maxSizeMb, bool hasAudio)
    {
        speed = Math.Clamp(speed, MinSpeed, MaxSpeed);
        double outDur = Math.Max(0.05, trimDurationSec / speed);

        if (maxSizeMb <= 0)
            return (outDur, 0, hasAudio ? 192 : 0);

        double totalBits = maxSizeMb * 1024.0 * 1024.0 * 8.0 * 0.96;
        double totalKbps = (totalBits / outDur) / 1000.0;

        int audioKbps = 0;
        if (hasAudio)
        {
            if (totalKbps > 1500) audioKbps = 128;
            else if (totalKbps > 600) audioKbps = 96;
            else if (totalKbps > 250) audioKbps = 64;
            else audioKbps = 48;
        }

        int videoKbps = (int)Math.Clamp(Math.Floor(totalKbps - audioKbps), 100.0, 500_000.0);
        return (outDur, videoKbps, audioKbps);
    }

    /// <summary>
    /// Creates a fast WPF MediaElement-compatible H.264/AAC MP4 proxy when an opened external video
    /// uses a container or codec (e.g. MKV/WebM/HEVC/AV1/VP9) that Windows Media Player cannot play natively.
    /// </summary>
    public static async Task<bool> CreateCompatiblePreviewAsync(string inputPath, string outputPath, bool hasAudio, CancellationToken ct = default)
    {
        FfmpegLocator.Initialize();
        var outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        string BuildPreviewArgs(bool useNvenc, string? hwaccel)
        {
            var sb = new StringBuilder();
            sb.Append("-y -hide_banner -loglevel error ");
            if (!string.IsNullOrEmpty(hwaccel))
                sb.Append($"-hwaccel {hwaccel} ");
            sb.Append($"-i \"{inputPath}\" -map 0:v:0 ");
            if (hasAudio) sb.Append("-map 0:a:0? -c:a aac -b:a 128k ");
            else sb.Append("-an ");
            sb.Append("-vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p\" ");
            if (useNvenc)
                sb.Append($"-c:v h264_nvenc -preset p1 -rc vbr -cq 23 -b:v 0 -movflags +faststart \"{outputPath}\"");
            else
                sb.Append($"-c:v libx264 -preset ultrafast -crf 23 -movflags +faststart \"{outputPath}\"");
            return sb.ToString();
        }

        bool tryNvenc = SettingsService.Current.PreferHardwareEncoding && FfmpegLocator.HasNvenc;
        string? hw = tryNvenc ? FfmpegLocator.PreferredHwaccel : null;
        bool ok = false;

        if (tryNvenc && !string.IsNullOrEmpty(hw))
        {
            (ok, _) = await RunFfmpegWithProgressAsync(BuildPreviewArgs(true, hw), 0, 0, 100, "", null, ct).ConfigureAwait(false);
        }
        if ((!ok || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0) && tryNvenc && !ct.IsCancellationRequested)
        {
            (ok, _) = await RunFfmpegWithProgressAsync(BuildPreviewArgs(true, null), 0, 0, 100, "", null, ct).ConfigureAwait(false);
        }
        if ((!ok || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0) && !ct.IsCancellationRequested)
        {
            (ok, _) = await RunFfmpegWithProgressAsync(BuildPreviewArgs(false, null), 0, 0, 100, "", null, ct).ConfigureAwait(false);
        }

        return ok && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
    }

    public static async Task<ExportResult> ExportAsync(
        ExportOptions opt,
        IProgress<(double percent, string status)>? progress = null,
        CancellationToken ct = default)
    {
        FfmpegLocator.Initialize();

        double speed = Math.Clamp(opt.Speed, MinSpeed, MaxSpeed);
        double trimDur = Math.Max(0.02, opt.EndSeconds - opt.StartSeconds);
        double outDur = Math.Max(0.02, trimDur / speed);
        double safeFps = Math.Clamp(opt.TargetFps > 0 ? opt.TargetFps : 30.0, 1.0, 240.0);

        string fullOutputPath = Path.GetFullPath(opt.OutputPath);
        var outDir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        string targetPath = Path.Combine(
            string.IsNullOrEmpty(outDir) ? SettingsService.TempRecordingsDir : outDir,
            $".tmp_export_{Guid.NewGuid():N}.mp4");

        try
        {
            // Hybrid fast input seek + exact filter-graph trim BEFORE speed scaling:
            // Skips decoding leading discarded frames on long videos while keeping frame accuracy.
            double fastSeek = opt.StartSeconds > 2.5 ? opt.StartSeconds - 2.0 : 0.0;
            string inputSeekArg = fastSeek > 0.0
                ? $"-ss {fastSeek.ToString("F6", CultureInfo.InvariantCulture)} "
                : "";
            string startStr = Math.Max(0.0, opt.StartSeconds - fastSeek).ToString("F6", CultureInfo.InvariantCulture);
            string endStr = Math.Max(0.0, opt.EndSeconds - fastSeek).ToString("F6", CultureInfo.InvariantCulture);
            string fpsStr = Math.Max(1, Math.Round(safeFps, 3)).ToString(CultureInfo.InvariantCulture);
            string ptsFactor = (1.0 / speed).ToString("F6", CultureInfo.InvariantCulture);

            string vf = Math.Abs(speed - 1.0) > 0.001
                ? $"trim=start={startStr}:end={endStr},setpts={ptsFactor}*(PTS-STARTPTS),fps={fpsStr},scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p"
                : $"trim=start={startStr}:end={endStr},setpts=PTS-STARTPTS,scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p";

            double clampedVol = Math.Clamp(opt.AudioVolume, 0.0, 1.0);
            bool includeAudio = opt.HasAudio && !opt.MuteAudio && (int)Math.Round(clampedVol * 100.0) > 0;

            string af = "";
            if (includeAudio)
            {
                var afParts = new List<string>
                {
                    $"atrim=start={startStr}:end={endStr}",
                    "asetpts=PTS-STARTPTS"
                };
                if (Math.Abs(speed - 1.0) > 0.001)
                    afParts.Add(BuildAtempoChain(speed));
                if (Math.Abs(clampedVol - 1.0) > 0.001)
                    afParts.Add($"volume={clampedVol.ToString("F4", CultureInfo.InvariantCulture)}");
                af = string.Join(",", afParts);
            }

            // Case 1: No file size cap -> GPU decode + NVENC encode with automatic CPU decode / libx264 fallback
            if (opt.MaxSizeMb <= 0)
            {
                progress?.Report((5, "正在匯出影片..."));
                bool useNvenc = opt.PreferNvenc && FfmpegLocator.HasNvenc;
                string? hwaccel = useNvenc ? FfmpegLocator.PreferredHwaccel : null;
                int gop = Math.Max(15, (int)Math.Round(safeFps / 2.0));

                string BuildSinglePassArgs(bool nvenc, string? hw)
                {
                    var sb = new StringBuilder();
                    sb.Append("-y -hide_banner -loglevel error -progress pipe:1 ");
                    if (!string.IsNullOrEmpty(hw))
                        sb.Append($"-hwaccel {hw} ");
                    sb.Append($"{inputSeekArg}-i \"{opt.InputPath}\" -map 0:v:0 -vf \"{vf}\" ");
                    if (includeAudio)
                        sb.Append($"-map 0:a:0? -af \"{af}\" -c:a aac -b:a 192k ");
                    else
                        sb.Append("-an ");

                    if (nvenc)
                        sb.Append($"-c:v h264_nvenc -preset p4 -tune hq -rc vbr -cq 18 -b:v 0 -g {gop} -r {fpsStr} ");
                    else
                        sb.Append($"-c:v libx264 -preset medium -crf 18 -g {gop} -r {fpsStr} ");

                    sb.Append($"-movflags +faststart \"{targetPath}\"");
                    return sb.ToString();
                }

                bool ok = false;
                string err = "";

                bool HasNonEmptyTarget() => File.Exists(targetPath) && new FileInfo(targetPath).Length > 0;

                if (useNvenc && !string.IsNullOrEmpty(hwaccel))
                {
                    (ok, err) = await RunFfmpegWithProgressAsync(BuildSinglePassArgs(true, hwaccel), outDur, 0, 100, "正在使用 GPU 匯出影片", progress, ct).ConfigureAwait(false);
                }
                if ((!ok || !HasNonEmptyTarget()) && useNvenc && !ct.IsCancellationRequested)
                {
                    (ok, err) = await RunFfmpegWithProgressAsync(BuildSinglePassArgs(true, null), outDur, 0, 100, "正在使用 GPU 匯出影片", progress, ct).ConfigureAwait(false);
                }
                if ((!ok || !HasNonEmptyTarget()) && !ct.IsCancellationRequested)
                {
                    if (useNvenc)
                        progress?.Report((5, "硬體編碼不支援此影片格式，改以軟體編碼匯出..."));
                    (ok, err) = await RunFfmpegWithProgressAsync(BuildSinglePassArgs(false, null), outDur, 0, 100, "正在匯出影片", progress, ct).ConfigureAwait(false);
                }

                if (!ok || !HasNonEmptyTarget())
                    return new ExportResult(false, opt.OutputPath, 0, $"匯出失敗：{err}");

                FinalizeOutputFile(targetPath, opt.OutputPath);
                long bytes = new FileInfo(opt.OutputPath).Length;
                return new ExportResult(true, opt.OutputPath, bytes, $"匯出完成 ({bytes / (1024.0 * 1024.0):F2} MB)");
            }

            // Case 2: Strict Max File Size cap (20MB / 50MB / 95MB / custom)
            // Prefer NVENC full-resolution 2-pass (-multipass fullres) on GPU, with automatic fallback to 2-pass libx264.
            long maxBytes = (long)(opt.MaxSizeMb * 1024.0 * 1024.0);
            double[] safetyMargins = [0.955, 0.88];
            bool tryNvencCapped = opt.PreferNvenc && FfmpegLocator.HasNvenc;
            string? cappedHwaccel = tryNvencCapped ? FfmpegLocator.PreferredHwaccel : null;

            for (int attempt = 0; attempt < safetyMargins.Length; attempt++)
            {
                double margin = safetyMargins[attempt];
                double totalBits = maxBytes * 8.0 * margin;
                double totalKbps = (totalBits / outDur) / 1000.0;

                int audioKbps = 0;
                if (includeAudio)
                {
                    if (totalKbps > 1500) audioKbps = 128;
                    else if (totalKbps > 600) audioKbps = 96;
                    else if (totalKbps > 250) audioKbps = 64;
                    else audioKbps = 48;
                }
                int videoKbps = (int)Math.Clamp(Math.Floor(totalKbps - audioKbps), 80.0, 500_000.0);
                int maxrateKbps = (int)Math.Ceiling(videoKbps * 1.15);
                int bufsizeKbps = Math.Max(videoKbps * 2, 500);
                int gop = Math.Max(15, (int)Math.Round(safeFps / 2.0));

                bool encoded = false;
                if (tryNvencCapped)
                {
                    string BuildNvencCappedArgs(string? hw)
                    {
                        var sb = new StringBuilder();
                        sb.Append("-y -hide_banner -loglevel error -progress pipe:1 ");
                        if (!string.IsNullOrEmpty(hw))
                            sb.Append($"-hwaccel {hw} ");
                        sb.Append($"{inputSeekArg}-i \"{opt.InputPath}\" -map 0:v:0 -vf \"{vf}\" ");
                        sb.Append($"-c:v h264_nvenc -preset p4 -tune hq -rc vbr -multipass fullres -b:v {videoKbps}k -maxrate {maxrateKbps}k -bufsize {bufsizeKbps}k ");
                        sb.Append($"-g {gop} -r {fpsStr} ");
                        if (includeAudio)
                            sb.Append($"-map 0:a:0? -af \"{af}\" -c:a aac -b:a {audioKbps}k ");
                        else
                            sb.Append("-an ");
                        sb.Append($"-movflags +faststart \"{targetPath}\"");
                        return sb.ToString();
                    }

                    bool nvOk = false;
                    if (!string.IsNullOrEmpty(cappedHwaccel))
                    {
                        (nvOk, _) = await RunFfmpegWithProgressAsync(
                            BuildNvencCappedArgs(cappedHwaccel), outDur, 0, 99, $"GPU 精準壓縮輸出 (≤ {opt.MaxSizeMb:G} MB, {videoKbps} kbps)", progress, ct).ConfigureAwait(false);
                        if (!nvOk) cappedHwaccel = null;
                    }
                    bool HasNonEmptyCappedTarget() => File.Exists(targetPath) && new FileInfo(targetPath).Length > 0;
                    if ((!nvOk || !HasNonEmptyCappedTarget()) && !ct.IsCancellationRequested)
                    {
                        (nvOk, _) = await RunFfmpegWithProgressAsync(
                            BuildNvencCappedArgs(null), outDur, 0, 99, $"GPU 精準壓縮輸出 (≤ {opt.MaxSizeMb:G} MB, {videoKbps} kbps)", progress, ct).ConfigureAwait(false);
                    }

                    if (nvOk && HasNonEmptyCappedTarget())
                    {
                        encoded = true;
                    }
                    else if (!ct.IsCancellationRequested)
                    {
                        tryNvencCapped = false;
                        progress?.Report((5, "GPU 限流編碼不支援此格式，改以軟體 2-Pass 精準壓縮..."));
                    }
                    else
                    {
                        return new ExportResult(false, opt.OutputPath, 0, "已取消匯出");
                    }
                }

                if (!encoded)
                {
                    string passLog = Path.Combine(SettingsService.TempRecordingsDir, $"passlog_{Guid.NewGuid():N}");
                    try
                    {
                        // Pass 1 (analysis -> NUL)
                        var p1 = new StringBuilder();
                        p1.Append("-y -hide_banner -loglevel error -progress pipe:1 ");
                        p1.Append($"{inputSeekArg}-i \"{opt.InputPath}\" -map 0:v:0 -vf \"{vf}\" ");
                        p1.Append($"-c:v libx264 -preset medium -b:v {videoKbps}k -maxrate {maxrateKbps}k -bufsize {bufsizeKbps}k ");
                        p1.Append($"-g {gop} -r {fpsStr} -pass 1 -passlogfile \"{passLog}\" -an -f null NUL");

                        var (ok1, err1) = await RunFfmpegWithProgressAsync(
                            p1.ToString(), outDur, 0, 45, $"計算最佳碼率 ({videoKbps} kbps, Pass 1/2)", progress, ct).ConfigureAwait(false);
                        if (!ok1)
                            return new ExportResult(false, opt.OutputPath, 0, $"Pass 1 失敗：{err1}");

                        // Pass 2 (actual encode)
                        var p2 = new StringBuilder();
                        p2.Append("-y -hide_banner -loglevel error -progress pipe:1 ");
                        p2.Append($"{inputSeekArg}-i \"{opt.InputPath}\" -map 0:v:0 -vf \"{vf}\" ");
                        p2.Append($"-c:v libx264 -preset medium -b:v {videoKbps}k -maxrate {maxrateKbps}k -bufsize {bufsizeKbps}k ");
                        p2.Append($"-g {gop} -r {fpsStr} -pass 2 -passlogfile \"{passLog}\" ");
                        if (includeAudio)
                            p2.Append($"-map 0:a:0? -af \"{af}\" -c:a aac -b:a {audioKbps}k ");
                        else
                            p2.Append("-an ");

                        p2.Append($"-movflags +faststart \"{targetPath}\"");

                        var (ok2, err2) = await RunFfmpegWithProgressAsync(
                            p2.ToString(), outDur, 45, 99, $"精準壓縮輸出 (≤ {opt.MaxSizeMb:G} MB, Pass 2/2)", progress, ct).ConfigureAwait(false);
                        if (!ok2 || !File.Exists(targetPath))
                            return new ExportResult(false, opt.OutputPath, 0, $"Pass 2 失敗：{err2}");
                    }
                    finally
                    {
                        foreach (var ext in new[] { "-0.log", "-0.log.mbtree" })
                        {
                            try { if (File.Exists(passLog + ext)) File.Delete(passLog + ext); } catch { }
                        }
                    }
                }

                long outBytes = new FileInfo(targetPath).Length;
                if (outBytes <= maxBytes || attempt == safetyMargins.Length - 1)
                {
                    FinalizeOutputFile(targetPath, opt.OutputPath);
                    progress?.Report((100, "完成"));
                    string msg = outBytes > maxBytes
                        ? $"匯出完成 ({outBytes / (1024.0 * 1024.0):F2} MB) — 已達最低畫質碼率下限，仍超出設定上限 {opt.MaxSizeMb:G} MB，建議縮短片段或提高上限"
                        : $"匯出完成 ({outBytes / (1024.0 * 1024.0):F2} MB / 上限 {opt.MaxSizeMb:G} MB)";
                    return new ExportResult(true, opt.OutputPath, outBytes, msg);
                }
            }

            return new ExportResult(false, opt.OutputPath, 0, "匯出失敗");
        }
        finally
        {
            if (File.Exists(targetPath))
            {
                try { File.Delete(targetPath); } catch { }
            }
        }
    }

    private static void FinalizeOutputFile(string targetPath, string finalOutputPath)
    {
        File.Move(targetPath, finalOutputPath, overwrite: true);
    }

    public static string BuildAtempoChain(double speed)
    {
        var filters = new List<string>();
        double rem = Math.Clamp(speed, MinSpeed, MaxSpeed);
        while (rem > 2.0)
        {
            filters.Add("atempo=2.0");
            rem /= 2.0;
        }
        while (rem < 0.5)
        {
            filters.Add("atempo=0.5");
            rem /= 0.5;
        }
        filters.Add($"atempo={rem.ToString("F5", CultureInfo.InvariantCulture)}");
        return string.Join(",", filters);
    }

    private static async Task<(bool ok, string err)> RunFfmpegWithProgressAsync(
        string args,
        double expectedDurSec,
        double pctStart,
        double pctEnd,
        string label,
        IProgress<(double percent, string status)>? progress,
        CancellationToken ct)
    {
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

        var errSb = new StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (errSb) errSb.AppendLine(e.Data); };
        p.Start();
        p.BeginErrorReadLine();

        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });

        // Never use p.StandardOutput.EndOfStream here: EndOfStream blocks synchronously on the caller's thread!
        while (true)
        {
            var line = await p.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal))
            {
                if (long.TryParse(line.AsSpan(12), out var us) && expectedDurSec > 0)
                {
                    double frac = Math.Clamp((us / 1_000_000.0) / expectedDurSec, 0, 1);
                    double pct = pctStart + frac * (pctEnd - pctStart);
                    progress?.Report((pct, $"{label} ({pct:F0}%)"));
                }
            }
        }

        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode == 0, errSb.ToString().Trim());
    }
}
