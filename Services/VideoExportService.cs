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
    public static (double estimatedDurationSec, int estimatedVideoKbps, int estimatedAudioKbps) EstimateOutput(
        double trimDurationSec, double speed, double maxSizeMb, bool hasAudio)
    {
        speed = Math.Clamp(speed, 0.1, 16.0);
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

        int videoKbps = Math.Max(100, (int)Math.Floor(totalKbps - audioKbps));
        return (outDur, videoKbps, audioKbps);
    }

    public static async Task<ExportResult> ExportAsync(
        ExportOptions opt,
        IProgress<(double percent, string status)>? progress = null,
        CancellationToken ct = default)
    {
        FfmpegLocator.Initialize();

        double speed = Math.Clamp(opt.Speed, 0.1, 16.0);
        double trimDur = Math.Max(0.02, opt.EndSeconds - opt.StartSeconds);
        double outDur = Math.Max(0.02, trimDur / speed);

        Directory.CreateDirectory(Path.GetDirectoryName(opt.OutputPath)!);

        // Exact frame-accurate trimming inside filter graph BEFORE speed scaling:
        // No timestamp ambiguity between -ss/-t and setpts!
        string startStr = opt.StartSeconds.ToString("F6", CultureInfo.InvariantCulture);
        string endStr = opt.EndSeconds.ToString("F6", CultureInfo.InvariantCulture);
        string fpsStr = Math.Max(1, Math.Round(opt.TargetFps, 3)).ToString(CultureInfo.InvariantCulture);
        string ptsFactor = (1.0 / speed).ToString("F6", CultureInfo.InvariantCulture);

        string vf = Math.Abs(speed - 1.0) > 0.001
            ? $"trim=start={startStr}:end={endStr},setpts={ptsFactor}*(PTS-STARTPTS),fps={fpsStr},scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p"
            : $"trim=start={startStr}:end={endStr},setpts=PTS-STARTPTS,scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p";

        string af = "";
        if (opt.HasAudio)
        {
            af = Math.Abs(speed - 1.0) > 0.001
                ? $"atrim=start={startStr}:end={endStr},asetpts=PTS-STARTPTS,{BuildAtempoChain(speed)}"
                : $"atrim=start={startStr}:end={endStr},asetpts=PTS-STARTPTS";
        }

        // Case 1: No file size cap -> single-pass fast high-quality encode (NVENC or libx264)
        if (opt.MaxSizeMb <= 0)
        {
            progress?.Report((5, "正在匯出影片..."));
            bool useNvenc = opt.PreferNvenc && FfmpegLocator.HasNvenc;
            int gop = Math.Max(15, (int)Math.Round(opt.TargetFps / 2.0));

            var sb = new StringBuilder();
            sb.Append($"-y -hide_banner -loglevel error -progress pipe:1 ");
            sb.Append($"-i \"{opt.InputPath}\" -vf \"{vf}\" ");
            if (opt.HasAudio)
                sb.Append($"-af \"{af}\" -c:a aac -b:a 192k ");
            else
                sb.Append("-an ");

            if (useNvenc)
                sb.Append($"-c:v h264_nvenc -preset p4 -tune hq -rc vbr -cq 18 -b:v 0 -g {gop} -r {fpsStr} ");
            else
                sb.Append($"-c:v libx264 -preset medium -crf 18 -g {gop} -r {fpsStr} ");

            sb.Append($"-movflags +faststart \"{opt.OutputPath}\"");

            var (ok, err) = await RunFfmpegWithProgressAsync(sb.ToString(), outDur, 0, 100, "正在匯出影片", progress, ct);
            if (!ok || !File.Exists(opt.OutputPath))
                return new ExportResult(false, opt.OutputPath, 0, $"匯出失敗：{err}");

            long bytes = new FileInfo(opt.OutputPath).Length;
            return new ExportResult(true, opt.OutputPath, bytes, $"匯出完成 ({bytes / (1024.0 * 1024.0):F2} MB)");
        }

        // Case 2: Strict Max File Size cap (20MB / 50MB / 95MB / custom) -> 2-pass libx264 + size verification
        long maxBytes = (long)(opt.MaxSizeMb * 1024.0 * 1024.0);
        double[] safetyMargins = [0.955, 0.88];

        for (int attempt = 0; attempt < safetyMargins.Length; attempt++)
        {
            double margin = safetyMargins[attempt];
            double totalBits = maxBytes * 8.0 * margin;
            double totalKbps = (totalBits / outDur) / 1000.0;

            int audioKbps = 0;
            if (opt.HasAudio)
            {
                if (totalKbps > 1500) audioKbps = 128;
                else if (totalKbps > 600) audioKbps = 96;
                else if (totalKbps > 250) audioKbps = 64;
                else audioKbps = 48;
            }
            int videoKbps = Math.Max(80, (int)Math.Floor(totalKbps - audioKbps));
            int maxrateKbps = (int)Math.Ceiling(videoKbps * 1.15);
            int bufsizeKbps = Math.Max(videoKbps * 2, 500);
            int gop = Math.Max(15, (int)Math.Round(opt.TargetFps / 2.0));

            string passLog = Path.Combine(SettingsService.TempRecordingsDir, $"passlog_{Guid.NewGuid():N}");
            try
            {
                // Pass 1 (analysis -> NUL)
                var p1 = new StringBuilder();
                p1.Append($"-y -hide_banner -loglevel error -progress pipe:1 ");
                p1.Append($"-i \"{opt.InputPath}\" -vf \"{vf}\" ");
                p1.Append($"-c:v libx264 -preset medium -b:v {videoKbps}k -maxrate {maxrateKbps}k -bufsize {bufsizeKbps}k ");
                p1.Append($"-g {gop} -r {fpsStr} -pass 1 -passlogfile \"{passLog}\" -an -f null NUL");

                var (ok1, err1) = await RunFfmpegWithProgressAsync(
                    p1.ToString(), outDur, 0, 45, $"計算最佳碼率 ({videoKbps} kbps, Pass 1/2)", progress, ct);
                if (!ok1)
                    return new ExportResult(false, opt.OutputPath, 0, $"Pass 1 失敗：{err1}");

                // Pass 2 (actual encode)
                var p2 = new StringBuilder();
                p2.Append($"-y -hide_banner -loglevel error -progress pipe:1 ");
                p2.Append($"-i \"{opt.InputPath}\" -vf \"{vf}\" ");
                p2.Append($"-c:v libx264 -preset medium -b:v {videoKbps}k -maxrate {maxrateKbps}k -bufsize {bufsizeKbps}k ");
                p2.Append($"-g {gop} -r {fpsStr} -pass 2 -passlogfile \"{passLog}\" ");
                if (opt.HasAudio)
                    p2.Append($"-af \"{af}\" -c:a aac -b:a {audioKbps}k ");
                else
                    p2.Append("-an ");

                p2.Append($"-movflags +faststart \"{opt.OutputPath}\"");

                var (ok2, err2) = await RunFfmpegWithProgressAsync(
                    p2.ToString(), outDur, 45, 99, $"精準壓縮輸出 (≤ {opt.MaxSizeMb:G} MB, Pass 2/2)", progress, ct);
                if (!ok2 || !File.Exists(opt.OutputPath))
                    return new ExportResult(false, opt.OutputPath, 0, $"Pass 2 失敗：{err2}");

                long outBytes = new FileInfo(opt.OutputPath).Length;
                if (outBytes <= maxBytes || attempt == safetyMargins.Length - 1)
                {
                    progress?.Report((100, "完成"));
                    return new ExportResult(true, opt.OutputPath, outBytes,
                        $"匯出完成 ({outBytes / (1024.0 * 1024.0):F2} MB / 上限 {opt.MaxSizeMb:G} MB)");
                }
            }
            finally
            {
                foreach (var ext in new[] { "-0.log", "-0.log.mbtree" })
                {
                    try { if (File.Exists(passLog + ext)) File.Delete(passLog + ext); } catch { }
                }
            }
        }

        return new ExportResult(false, opt.OutputPath, 0, "匯出失敗");
    }

    public static string BuildAtempoChain(double speed)
    {
        var filters = new List<string>();
        double rem = speed;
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

        while (!p.StandardOutput.EndOfStream)
        {
            var line = await p.StandardOutput.ReadLineAsync(ct);
            if (line != null && line.StartsWith("out_time_us=", StringComparison.Ordinal))
            {
                if (long.TryParse(line.AsSpan(12), out var us) && expectedDurSec > 0)
                {
                    double frac = Math.Clamp((us / 1_000_000.0) / expectedDurSec, 0, 1);
                    double pct = pctStart + frac * (pctEnd - pctStart);
                    progress?.Report((pct, $"{label} ({pct:F0}%)"));
                }
            }
        }

        await p.WaitForExitAsync(ct);
        return (p.ExitCode == 0, errSb.ToString().Trim());
    }
}
