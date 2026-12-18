using System.Diagnostics;
using System.IO;
using System.Text;

namespace SnippingToolPlus.Services;

public static class FfmpegLocator
{
    public static string FfmpegPath { get; private set; } = "ffmpeg";
    public static string FfprobePath { get; private set; } = "ffprobe";
    private static volatile bool _hasNvenc;
    public static bool HasNvenc
    {
        get => _hasNvenc;
        private set => _hasNvenc = value;
    }
    public static bool HasDdagrab { get; private set; }
    private static volatile bool _hasCudaHwaccel;
    public static bool HasCudaHwaccel
    {
        get => _hasCudaHwaccel;
        private set => _hasCudaHwaccel = value;
    }
    private static volatile bool _hasD3d11vaHwaccel;
    public static bool HasD3d11vaHwaccel
    {
        get => _hasD3d11vaHwaccel;
        private set => _hasD3d11vaHwaccel = value;
    }
    public static string? PreferredHwaccel =>
        HasCudaHwaccel ? "cuda" :
        HasD3d11vaHwaccel ? "d3d11va" :
        null;
    public static string LastNvencProbeError { get; private set; } = "";

    private static readonly object InitLock = new();
    private static bool _initialized;

    public static void Initialize()
    {
        lock (InitLock)
        {
            if (_initialized) return;
            _initialized = true;

            FfmpegPath = FindExecutable("ffmpeg.exe");
            FfprobePath = FindExecutable("ffprobe.exe");

            try
            {
                var enc = RunQuick(FfmpegPath, "-hide_banner -encoders");
                bool listedNvenc = enc.Contains("h264_nvenc", StringComparison.OrdinalIgnoreCase);
                HasNvenc = listedNvenc && ProbeHardwareEncoder(FfmpegPath, "h264_nvenc");

                var flt = RunQuick(FfmpegPath, "-hide_banner -filters");
                HasDdagrab = flt.Contains("ddagrab", StringComparison.OrdinalIgnoreCase);

                var hw = RunQuick(FfmpegPath, "-hide_banner -hwaccels");
                HasD3d11vaHwaccel = ContainsHwaccel(hw, "d3d11va");
                HasCudaHwaccel = HasNvenc && ContainsHwaccel(hw, "cuda");
            }
            catch
            {
                HasNvenc = false;
                HasDdagrab = false;
                HasCudaHwaccel = false;
                HasD3d11vaHwaccel = false;
            }
        }
    }

    public static void MarkNvencUnavailable()
    {
        HasNvenc = false;
        HasCudaHwaccel = false;
    }

    private static bool ContainsHwaccel(string hwaccelsOutput, string name)
    {
        foreach (var rawLine in hwaccelsOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawLine.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool ProbeHardwareEncoder(string exe, string encoderName)
    {
        try
        {
            using var p = new Process();
            p.StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=256x256:d=0.05 -frames:v 1 -c:v {encoderName} -preset p4 -tune hq -rc vbr -f null -",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = true,
            };
            var errSb = new StringBuilder();
            var errLock = new object();
            p.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    lock (errLock) errSb.AppendLine(e.Data);
                }
            };
            p.Start();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(5000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                LastNvencProbeError = "NVENC probe timed out (5000ms).";
                return false;
            }
            p.WaitForExit(); // Flush async stderr callbacks
            if (p.ExitCode != 0)
            {
                lock (errLock) LastNvencProbeError = errSb.ToString().Trim();
                return false;
            }
            LastNvencProbeError = "";
            return true;
        }
        catch (Exception ex)
        {
            LastNvencProbeError = ex.Message;
            return false;
        }
    }

    private static string FindExecutable(string exeName)
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "tools", exeName),
            Path.Combine(baseDir, exeName),
        };

        var customDir = Environment.GetEnvironmentVariable("FFMPEG_BIN_DIR");
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            candidates.Insert(0, Path.Combine(customDir.Trim(), exeName));
        }

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        // Search PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(full)) return full;
            }
            catch { }
        }

        return Path.GetFileNameWithoutExtension(exeName);
    }

    private static string RunQuick(string exe, string args)
    {
        using var p = new Process();
        p.StartInfo = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var stdoutSb = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) stdoutSb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, _) => { };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(4000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
        }
        return stdoutSb.ToString();
    }
}
