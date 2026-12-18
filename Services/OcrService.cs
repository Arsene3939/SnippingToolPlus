using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace SnippingToolPlus.Services;

public record OcrWordResult(string Text, Rect BoundsPx);

public record OcrLineResult(string Text, Rect BoundsPx, List<OcrWordResult> Words);

public record OcrRecognitionResult(
    bool Success,
    string EngineName,
    string FullText,
    List<OcrLineResult> Lines,
    string? ErrorMessage = null);

/// <summary>
/// Dual-engine offline OCR service:
/// 1. Tries Windows 11 Snipping Tool's OneOCR (oneocr.dll + oneocr.onemodel + onnxruntime.dll)
///    when available in a user-accessible directory (no Microsoft binaries bundled in repo).
///    The native session (ONNX Runtime model weights &amp; arena, ~200–450 MB) is automatically
///    unloaded after 60 seconds of inactivity or when the app hides to the system tray.
/// 2. Automatically falls back to the official Windows.Media.Ocr.OcrEngine WinRT API,
///    which is built into Windows 10 (1803+) and Windows 11.
/// </summary>
public static class OcrService
{
    private const int OneOcrIdleTimeoutMs = 60_000;
    private const int LargeBufferThresholdBytes = 1024 * 1024;

    private static readonly SemaphoreSlim OneOcrSem = new(1, 1);
    private static readonly Timer OneOcrIdleTimer = new(_ => ReleaseIdleResources(), null, Timeout.Infinite, Timeout.Infinite);
    private static OneOcrSession? _cachedOneOcr;
    private static bool _oneOcrLoadFailed;
    private static int _warmUpInFlight;

    /// <summary>
    /// Pre-warms the OneOCR session on a background thread when entering Text Extractor mode
    /// so cold-start model loading overlaps with user interaction.
    /// </summary>
    public static void WarmUpAsync()
    {
        if (Volatile.Read(ref _oneOcrLoadFailed) || Volatile.Read(ref _cachedOneOcr) != null)
            return;
        if (Interlocked.Exchange(ref _warmUpInFlight, 1) != 0)
            return;

        _ = Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                await OneOcrSem.WaitAsync().ConfigureAwait(false);
                acquired = true;
                if (!_oneOcrLoadFailed && _cachedOneOcr == null)
                {
                    _cachedOneOcr = OneOcrSession.TryCreate();
                    if (_cachedOneOcr == null)
                        _oneOcrLoadFailed = true;
                    else
                        OneOcrIdleTimer.Change(OneOcrIdleTimeoutMs, Timeout.Infinite);
                }
            }
            catch
            {
                _oneOcrLoadFailed = true;
            }
            finally
            {
                if (acquired) OneOcrSem.Release();
                Interlocked.Exchange(ref _warmUpInFlight, 0);
            }
        });
    }

    /// <summary>
    /// Releases the cached OneOCR pipeline &amp; ONNX Runtime arena if no recognition is currently running.
    /// The underlying DLL handles remain loaded to avoid ONNX Runtime loader-lock deadlocks on reload.
    /// </summary>
    public static void ReleaseIdleResources()
    {
        if (!OneOcrSem.Wait(0))
            return;

        try
        {
            OneOcrIdleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            var session = _cachedOneOcr;
            _cachedOneOcr = null;
            if (session != null)
            {
                try { session.Dispose(); } catch { }
            }
        }
        finally
        {
            OneOcrSem.Release();
        }
    }

    /// <summary>
    /// Joins recognized text lines, optionally removing line breaks cleanly (preserving spaces between
    /// Latin/digit tokens while avoiding spurious spaces between CJK characters).
    /// </summary>
    public static string FormatJoinedText(IEnumerable<string> lines, bool removeLineBreaks)
    {
        var nonEmpty = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (nonEmpty.Count == 0) return "";
        if (!removeLineBreaks) return string.Join(Environment.NewLine, nonEmpty);

        var sb = new StringBuilder();
        foreach (var line in nonEmpty)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (sb.Length > 0)
            {
                char prev = sb[^1];
                char next = trimmed[0];
                if (!IsCjk(prev) && !IsCjk(next))
                    sb.Append(' ');
            }
            sb.Append(trimmed);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Joins individual words belonging to the same line cleanly.
    /// </summary>
    public static string JoinWordsInLine(IEnumerable<string> words)
    {
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            if (string.IsNullOrEmpty(w)) continue;
            if (sb.Length > 0)
            {
                char prev = sb[^1];
                char next = w[0];
                if (!char.IsWhiteSpace(prev) && !char.IsWhiteSpace(next) && !IsCjk(prev) && !IsCjk(next))
                    sb.Append(' ');
            }
            sb.Append(w);
        }
        return sb.ToString();
    }

    private static bool IsCjk(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3400' && c <= '\u4DBF') ||
        (c >= '\u3000' && c <= '\u30FF') ||
        (c >= '\uFF00' && c <= '\uFFEF') ||
        (c >= '\uAC00' && c <= '\uD7AF');

    public static async Task<OcrRecognitionResult> RecognizeAsync(BitmapSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        BitmapSource frozen = source;
        if (!frozen.IsFrozen)
        {
            frozen = source.Clone();
            frozen.Freeze();
        }

        return await Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();

            // 1. Try OneOCR first (Windows 11 Snipping Tool engine, or manually placed on Windows 10)
            var oneOcrRes = await TryRecognizeWithOneOcrAsync(frozen, ct).ConfigureAwait(false);
            if (oneOcrRes != null && oneOcrRes.Success)
                return oneOcrRes;

            ct.ThrowIfCancellationRequested();

            // 2. Fallback to built-in Windows.Media.Ocr (official Win10 1803+ / Win11 API)
            return await RecognizeWithWindowsOcrAsync(frozen, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static async Task<OcrRecognitionResult?> TryRecognizeWithOneOcrAsync(BitmapSource source, CancellationToken ct)
    {
        if (source.PixelWidth < 50 || source.PixelHeight < 50 ||
            source.PixelWidth > 10000 || source.PixelHeight > 10000)
        {
            return null;
        }

        if (Volatile.Read(ref _oneOcrLoadFailed) && Volatile.Read(ref _cachedOneOcr) == null)
            return null;

        bool acquired = false;
        try
        {
            await OneOcrSem.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            if (_oneOcrLoadFailed && _cachedOneOcr == null)
                return null;

            _cachedOneOcr ??= OneOcrSession.TryCreate();
            if (_cachedOneOcr == null)
            {
                _oneOcrLoadFailed = true;
                return null;
            }

            ct.ThrowIfCancellationRequested();
            return _cachedOneOcr.Recognize(source);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            if (acquired)
            {
                _oneOcrLoadFailed = true;
                try { _cachedOneOcr?.Dispose(); } catch { }
                _cachedOneOcr = null;
                OneOcrIdleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            return null;
        }
        finally
        {
            if (acquired)
            {
                if (_cachedOneOcr != null)
                    OneOcrIdleTimer.Change(OneOcrIdleTimeoutMs, Timeout.Infinite);
                OneOcrSem.Release();
            }
        }
    }

    private static async Task<OcrRecognitionResult> RecognizeWithWindowsOcrAsync(BitmapSource source, CancellationToken ct)
    {
        try
        {
            OcrEngine? engine = CreateBestWindowsOcrEngine();
            if (engine == null)
            {
                return new OcrRecognitionResult(
                    Success: false,
                    EngineName: "Windows OCR",
                    FullText: "",
                    Lines: [],
                    ErrorMessage: "系統尚未安裝可用的 OCR 語言包。請前往「設定 → 時間與語言 → 語言 → 語言選項 → 光學字元辨識」安裝繁體中文或英文語言包。");
            }

            ct.ThrowIfCancellationRequested();

            BitmapSource pbgra = source.Format == PixelFormats.Pbgra32 || source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
            int w = pbgra.PixelWidth;
            int h = pbgra.PixelHeight;
            int stride = w * 4;
            long totalBytesLong = (long)stride * h;
            if (totalBytesLong <= 0 || totalBytesLong > int.MaxValue)
                return new OcrRecognitionResult(false, "Windows OCR", "", [], "影像尺寸超出限制。");

            int totalBytes = (int)totalBytesLong;
            bool pooled = totalBytes <= LargeBufferThresholdBytes;
            // Avoid retaining multi-MB LOH arrays in ArrayPool<byte>.Shared TLS/per-core buckets.
            byte[] pixels = pooled
                ? ArrayPool<byte>.Shared.Rent(totalBytes)
                : GC.AllocateUninitializedArray<byte>(totalBytes);
            SoftwareBitmap softBmp;
            try
            {
                pbgra.CopyPixels(pixels, stride, 0);
                var alphaMode = pbgra.Format == PixelFormats.Bgra32
                    ? BitmapAlphaMode.Straight
                    : BitmapAlphaMode.Premultiplied;
                softBmp = SoftwareBitmap.CreateCopyFromBuffer(
                    pixels.AsBuffer(0, totalBytes),
                    BitmapPixelFormat.Bgra8,
                    w, h, alphaMode);
            }
            finally
            {
                if (pooled)
                    ArrayPool<byte>.Shared.Return(pixels);
            }
            using var _softBmpGuard = softBmp;

            ct.ThrowIfCancellationRequested();

            var ocrResult = await engine.RecognizeAsync(softBmp);
            var lines = new List<OcrLineResult>(ocrResult.Lines.Count);
            var sb = new StringBuilder();

            foreach (var line in ocrResult.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.Text)) continue;

                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                var words = new List<OcrWordResult>(line.Words.Count);

                foreach (var word in line.Words)
                {
                    var r = word.BoundingRect;
                    if (r.Width > 0 && r.Height > 0)
                    {
                        if (r.X < minX) minX = r.X;
                        if (r.Y < minY) minY = r.Y;
                        if (r.X + r.Width > maxX) maxX = r.X + r.Width;
                        if (r.Y + r.Height > maxY) maxY = r.Y + r.Height;

                        if (!string.IsNullOrWhiteSpace(word.Text))
                        {
                            words.Add(new OcrWordResult(word.Text, new Rect(r.X, r.Y, r.Width, r.Height)));
                        }
                    }
                }

                Rect bounds = (minX < maxX && minY < maxY)
                    ? new Rect(minX, minY, maxX - minX, maxY - minY)
                    : Rect.Empty;

                if (words.Count == 0 && !bounds.IsEmpty)
                    words.Add(new OcrWordResult(line.Text, bounds));

                lines.Add(new OcrLineResult(line.Text, bounds, words));
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(line.Text);
            }

            string engineLabel = $"Windows OCR ({engine.RecognizerLanguage.LanguageTag})";
            return new OcrRecognitionResult(
                Success: true,
                EngineName: engineLabel,
                FullText: sb.ToString(),
                Lines: lines);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new OcrRecognitionResult(
                Success: false,
                EngineName: "Windows OCR",
                FullText: "",
                Lines: [],
                ErrorMessage: $"文字辨識失敗：{ex.Message}");
        }
    }

    private static OcrEngine? CreateBestWindowsOcrEngine()
    {
        var userEngine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (userEngine != null) return userEngine;

        string[] preferred = ["zh-Hant", "zh-TW", "zh-HK", "zh-Hans", "zh-CN", "ja", "en"];
        var available = OcrEngine.AvailableRecognizerLanguages;

        foreach (var tag in preferred)
        {
            var lang = available.FirstOrDefault(l => l.LanguageTag.StartsWith(tag, StringComparison.OrdinalIgnoreCase));
            if (lang != null)
            {
                var eng = OcrEngine.TryCreateFromLanguage(lang);
                if (eng != null) return eng;
            }
        }

        foreach (var lang in available)
        {
            var eng = OcrEngine.TryCreateFromLanguage(lang);
            if (eng != null) return eng;
        }

        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ImageStructure
    {
        public int Type;
        public int Width;
        public int Height;
        public int Reserved;
        public long StepSize;
        public IntPtr DataPtr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BoundingBox
    {
        public float X1, Y1, X2, Y2, X3, Y3, X4, Y4;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long FnCreateHandle(out long handle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long FnSetByteOption(long handle, byte value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long FnSetLongOption(long handle, long value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long FnCreateOcrPipeline(byte[] modelPathUtf8, byte[] modelKeyUtf8, long initOptions, out long pipeline);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long FnRunOcrPipeline(long pipeline, ref ImageStructure img, long processOptions, out long ocrResult);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long FnGetLongFromHandle(long handle, out long value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long FnGetChildHandle(long handle, long index, out long childHandle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long FnGetPtrFromHandle(long handle, out IntPtr ptr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FnReleaseHandle(long handle);

    /// <summary>
    /// Process-lifetime native module wrapper for oneocr.dll and onnxruntime.dll.
    /// Loaded at most once and intentionally never freed mid-process to avoid ONNX Runtime
    /// global OrtEnv/thread-pool loader-lock deadlocks when recreating sessions after idle unload.
    /// </summary>
    private sealed class OneOcrNativeModule
    {
        private static readonly Lazy<OneOcrNativeModule?> s_lazyInstance =
            new(LoadModule, LazyThreadSafetyMode.ExecutionAndPublication);

        public readonly byte[] ModelPathUtf8;
        public readonly FnCreateHandle CreateInitOptions;
        public readonly FnSetByteOption SetDelayLoad;
        public readonly FnCreateOcrPipeline CreatePipeline;
        public readonly FnCreateHandle CreateProcessOptions;
        public readonly FnSetLongOption SetMaxLines;
        public readonly FnRunOcrPipeline RunPipeline;
        public readonly FnGetLongFromHandle GetLineCount;
        public readonly FnGetChildHandle GetLine;
        public readonly FnGetPtrFromHandle GetLineContent;
        public readonly FnGetPtrFromHandle GetLineBoundingBox;
        public readonly FnGetLongFromHandle? GetWordCount;
        public readonly FnGetChildHandle? GetWord;
        public readonly FnGetPtrFromHandle? GetWordContent;
        public readonly FnGetPtrFromHandle? GetWordBoundingBox;
        public readonly FnReleaseHandle ReleaseResult;
        public readonly FnReleaseHandle ReleaseInitOptions;
        public readonly FnReleaseHandle ReleasePipeline;
        public readonly FnReleaseHandle ReleaseProcessOptions;

        private OneOcrNativeModule(
            byte[] modelPathUtf8,
            FnCreateHandle createInitOptions,
            FnSetByteOption setDelayLoad,
            FnCreateOcrPipeline createPipeline,
            FnCreateHandle createProcessOptions,
            FnSetLongOption setMaxLines,
            FnRunOcrPipeline runPipeline,
            FnGetLongFromHandle getLineCount,
            FnGetChildHandle getLine,
            FnGetPtrFromHandle getLineContent,
            FnGetPtrFromHandle getLineBoundingBox,
            FnGetLongFromHandle? getWordCount,
            FnGetChildHandle? getWord,
            FnGetPtrFromHandle? getWordContent,
            FnGetPtrFromHandle? getWordBoundingBox,
            FnReleaseHandle releaseResult,
            FnReleaseHandle releaseInitOptions,
            FnReleaseHandle releasePipeline,
            FnReleaseHandle releaseProcessOptions)
        {
            ModelPathUtf8 = modelPathUtf8;
            CreateInitOptions = createInitOptions;
            SetDelayLoad = setDelayLoad;
            CreatePipeline = createPipeline;
            CreateProcessOptions = createProcessOptions;
            SetMaxLines = setMaxLines;
            RunPipeline = runPipeline;
            GetLineCount = getLineCount;
            GetLine = getLine;
            GetLineContent = getLineContent;
            GetLineBoundingBox = getLineBoundingBox;
            GetWordCount = getWordCount;
            GetWord = getWord;
            GetWordContent = getWordContent;
            GetWordBoundingBox = getWordBoundingBox;
            ReleaseResult = releaseResult;
            ReleaseInitOptions = releaseInitOptions;
            ReleasePipeline = releasePipeline;
            ReleaseProcessOptions = releaseProcessOptions;
        }

        public static OneOcrNativeModule? TryGetOrLoad() => s_lazyInstance.Value;

        private static OneOcrNativeModule? LoadModule()
        {
            var dir = FindOneOcrDirectory();
            if (dir == null) return null;

            string dllPath = Path.Combine(dir, "oneocr.dll");
            string modelPath = Path.Combine(dir, "oneocr.onemodel");
            string onnxPath = Path.Combine(dir, "onnxruntime.dll");

            // Preload sibling onnxruntime.dll so oneocr.dll resolves it cleanly without mutating global DLL search path
            if (!NativeLibrary.TryLoad(onnxPath, out IntPtr onnxHandle))
                return null;

            if (!NativeLibrary.TryLoad(dllPath, out IntPtr dllHandle))
            {
                try { NativeLibrary.Free(onnxHandle); } catch { }
                return null;
            }

            if (!TryGetFn<FnCreateHandle>(dllHandle, "CreateOcrInitOptions", out var createInit) ||
                !TryGetFn<FnSetByteOption>(dllHandle, "OcrInitOptionsSetUseModelDelayLoad", out var setDelayLoad) ||
                !TryGetFn<FnCreateOcrPipeline>(dllHandle, "CreateOcrPipeline", out var createPipeline) ||
                !TryGetFn<FnCreateHandle>(dllHandle, "CreateOcrProcessOptions", out var createProcOpts) ||
                !TryGetFn<FnSetLongOption>(dllHandle, "OcrProcessOptionsSetMaxRecognitionLineCount", out var setMaxLines) ||
                !TryGetFn<FnRunOcrPipeline>(dllHandle, "RunOcrPipeline", out var runPipeline) ||
                !TryGetFn<FnGetLongFromHandle>(dllHandle, "GetOcrLineCount", out var getLineCount) ||
                !TryGetFn<FnGetChildHandle>(dllHandle, "GetOcrLine", out var getLine) ||
                !TryGetFn<FnGetPtrFromHandle>(dllHandle, "GetOcrLineContent", out var getLineContent) ||
                !TryGetFn<FnGetPtrFromHandle>(dllHandle, "GetOcrLineBoundingBox", out var getLineBbox) ||
                !TryGetFn<FnReleaseHandle>(dllHandle, "ReleaseOcrResult", out var relResult) ||
                !TryGetFn<FnReleaseHandle>(dllHandle, "ReleaseOcrInitOptions", out var relInitFn) ||
                !TryGetFn<FnReleaseHandle>(dllHandle, "ReleaseOcrPipeline", out var relPipeFn) ||
                !TryGetFn<FnReleaseHandle>(dllHandle, "ReleaseOcrProcessOptions", out var relProcFn))
            {
                return null;
            }

            TryGetFn<FnGetLongFromHandle>(dllHandle, "GetOcrLineWordCount", out var getWordCount);
            TryGetFn<FnGetChildHandle>(dllHandle, "GetOcrWord", out var getWord);
            TryGetFn<FnGetPtrFromHandle>(dllHandle, "GetOcrWordContent", out var getWordContent);
            TryGetFn<FnGetPtrFromHandle>(dllHandle, "GetOcrWordBoundingBox", out var getWordBbox);

            return new OneOcrNativeModule(
                Encoding.UTF8.GetBytes(modelPath + "\0"),
                createInit, setDelayLoad, createPipeline, createProcOpts, setMaxLines,
                runPipeline, getLineCount, getLine, getLineContent, getLineBbox,
                getWordCount, getWord, getWordContent, getWordBbox,
                relResult, relInitFn, relPipeFn, relProcFn);
        }

        private static bool TryGetFn<TDelegate>(IntPtr lib, string name, out TDelegate fn) where TDelegate : Delegate
        {
            if (NativeLibrary.TryGetExport(lib, name, out IntPtr addr) && addr != IntPtr.Zero)
            {
                fn = Marshal.GetDelegateForFunctionPointer<TDelegate>(addr);
                return true;
            }
            fn = null!;
            return false;
        }

        private static string? FindOneOcrDirectory()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SnippingToolPlus", "OneOcr"),
                Path.Combine(AppContext.BaseDirectory, "OneOcr"),
                AppContext.BaseDirectory,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "oneocr")
            };

            // Also probe Windows 11 Microsoft.ScreenSketch package folder if accessible
            try
            {
                var winApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
                if (Directory.Exists(winApps))
                {
                    foreach (var pkg in Directory.EnumerateDirectories(winApps, "Microsoft.ScreenSketch_*_x64__*"))
                    {
                        candidates.Add(Path.Combine(pkg, "SnippingTool"));
                    }
                }
            }
            catch { }

            foreach (var dir in candidates)
            {
                try
                {
                    if (Directory.Exists(dir) &&
                        File.Exists(Path.Combine(dir, "oneocr.dll")) &&
                        File.Exists(Path.Combine(dir, "oneocr.onemodel")) &&
                        File.Exists(Path.Combine(dir, "onnxruntime.dll")))
                    {
                        return dir;
                    }
                }
                catch { }
            }

            return null;
        }
    }

    private sealed class OneOcrSession : IDisposable
    {
        private static readonly byte[] ModelKeyUtf8 =
            Encoding.UTF8.GetBytes("kj)TGtrK>f]b[Piow.gU+nC@s\"\"\"\"\"\"4\0");

        private readonly OneOcrNativeModule _mod;
        private readonly long _initOptions;
        private readonly long _pipeline;
        private readonly long _processOptions;
        private bool _disposed;

        private OneOcrSession(OneOcrNativeModule mod, long initOptions, long pipeline, long processOptions)
        {
            _mod = mod;
            _initOptions = initOptions;
            _pipeline = pipeline;
            _processOptions = processOptions;
        }

        public static OneOcrSession? TryCreate()
        {
            var mod = OneOcrNativeModule.TryGetOrLoad();
            if (mod == null) return null;

            long initOptions = 0;
            long pipeline = 0;
            long processOptions = 0;

            try
            {
                if (mod.CreateInitOptions(out initOptions) != 0)
                    throw new InvalidOperationException("OneOCR init options failed");
                if (mod.SetDelayLoad(initOptions, 0) != 0)
                    throw new InvalidOperationException("OneOCR delay-load option failed");

                if (mod.CreatePipeline(mod.ModelPathUtf8, ModelKeyUtf8, initOptions, out pipeline) != 0)
                    throw new InvalidOperationException("OneOCR pipeline init failed");

                if (mod.CreateProcessOptions(out processOptions) != 0)
                    throw new InvalidOperationException("OneOCR process options init failed");

                if (mod.SetMaxLines(processOptions, 1000) != 0)
                    throw new InvalidOperationException("OneOCR max line option failed");

                return new OneOcrSession(mod, initOptions, pipeline, processOptions);
            }
            catch
            {
                if (processOptions != 0) try { mod.ReleaseProcessOptions(processOptions); } catch { }
                if (pipeline != 0) try { mod.ReleasePipeline(pipeline); } catch { }
                if (initOptions != 0) try { mod.ReleaseInitOptions(initOptions); } catch { }
                return null;
            }
        }

        public unsafe OcrRecognitionResult Recognize(BitmapSource source)
        {
            // Screenshots are opaque (alpha=255), so Pbgra32 and Bgra32 have identical byte layout.
            BitmapSource bgra = source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Pbgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            int stride = w * 4;
            long totalBytesLong = (long)stride * h;
            if (totalBytesLong <= 0 || totalBytesLong > int.MaxValue)
                return new OcrRecognitionResult(false, "OneOCR", "", [], "影像尺寸超出限制");

            int totalBytes = (int)totalBytesLong;
            void* nativeBuf = NativeMemory.Alloc((nuint)totalBytes);
            long resultHandle = 0;
            try
            {
                bgra.CopyPixels(Int32Rect.Empty, (IntPtr)nativeBuf, totalBytes, stride);
                var img = new ImageStructure
                {
                    Type = 3, // BGRA 8-bit 4-channel
                    Width = w,
                    Height = h,
                    Reserved = 0,
                    StepSize = stride,
                    DataPtr = (IntPtr)nativeBuf
                };

                if (_mod.RunPipeline(_pipeline, ref img, _processOptions, out resultHandle) != 0 || resultHandle == 0)
                {
                    return new OcrRecognitionResult(false, "OneOCR", "", [], "OneOCR 執行失敗");
                }

                if (_mod.GetLineCount(resultHandle, out long lineCount) != 0 || lineCount <= 0)
                {
                    return new OcrRecognitionResult(true, "OneOCR", "", []);
                }

                var lines = new List<OcrLineResult>((int)Math.Min(lineCount, 2000));
                var sb = new StringBuilder();

                for (long i = 0; i < lineCount; i++)
                {
                    if (_mod.GetLine(resultHandle, i, out long lineHandle) != 0 || lineHandle == 0) continue;
                    if (_mod.GetLineContent(lineHandle, out IntPtr textPtr) != 0 || textPtr == IntPtr.Zero) continue;

                    string? text = Marshal.PtrToStringUTF8(textPtr);
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    Rect bounds = ReadBoundingRect(lineHandle, _mod.GetLineBoundingBox);
                    var words = ReadLineWords(lineHandle);
                    if (words.Count == 0 && !bounds.IsEmpty)
                        words.Add(new OcrWordResult(text, bounds));

                    lines.Add(new OcrLineResult(text, bounds, words));
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(text);
                }

                return new OcrRecognitionResult(true, "OneOCR", sb.ToString(), lines);
            }
            finally
            {
                if (resultHandle != 0)
                {
                    try { _mod.ReleaseResult(resultHandle); } catch { }
                }
                NativeMemory.Free(nativeBuf);
            }
        }

        private List<OcrWordResult> ReadLineWords(long lineHandle)
        {
            var words = new List<OcrWordResult>();
            if (_mod.GetWordCount == null || _mod.GetWord == null || _mod.GetWordContent == null || _mod.GetWordBoundingBox == null)
                return words;

            if (_mod.GetWordCount(lineHandle, out long wordCount) != 0 || wordCount <= 0)
                return words;

            int cap = (int)Math.Min(wordCount, 500);
            for (long j = 0; j < cap; j++)
            {
                if (_mod.GetWord(lineHandle, j, out long wordHandle) != 0 || wordHandle == 0) continue;
                if (_mod.GetWordContent(wordHandle, out IntPtr wPtr) != 0 || wPtr == IntPtr.Zero) continue;
                string? wText = Marshal.PtrToStringUTF8(wPtr);
                if (string.IsNullOrWhiteSpace(wText)) continue;

                Rect wBounds = ReadBoundingRect(wordHandle, _mod.GetWordBoundingBox);
                if (!wBounds.IsEmpty)
                    words.Add(new OcrWordResult(wText, wBounds));
            }
            return words;
        }

        private static Rect ReadBoundingRect(long handle, FnGetPtrFromHandle getter)
        {
            if (getter(handle, out IntPtr bboxPtr) != 0 || bboxPtr == IntPtr.Zero)
                return Rect.Empty;

            var bb = Marshal.PtrToStructure<BoundingBox>(bboxPtr);
            float minX = Math.Min(Math.Min(bb.X1, bb.X2), Math.Min(bb.X3, bb.X4));
            float maxX = Math.Max(Math.Max(bb.X1, bb.X2), Math.Max(bb.X3, bb.X4));
            float minY = Math.Min(Math.Min(bb.Y1, bb.Y2), Math.Min(bb.Y3, bb.Y4));
            float maxY = Math.Max(Math.Max(bb.Y1, bb.Y2), Math.Max(bb.Y3, bb.Y4));
            return (maxX > minX && maxY > minY)
                ? new Rect(minX, minY, maxX - minX, maxY - minY)
                : Rect.Empty;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { if (_processOptions != 0) _mod.ReleaseProcessOptions(_processOptions); } catch { }
            try { if (_pipeline != 0) _mod.ReleasePipeline(_pipeline); } catch { }
            try { if (_initOptions != 0) _mod.ReleaseInitOptions(_initOptions); } catch { }
        }
    }
}
