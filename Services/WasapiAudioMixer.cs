using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SnippingToolPlus.Services;

/// <summary>
/// Pure P/Invoke WASAPI Loopback (System Audio) + Capture (Microphone) real-time 48kHz Stereo Float32 mixer.
/// Writes a standard IEEE Float32 WAV file with wall-clock-paced silence filling so A/V sync stays dead-on,
/// supporting instant live mute/unmute toggles with zero named-pipe backpressure.
/// </summary>
public sealed class WasapiAudioMixer : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    private const int ChunkMs = 10;
    private const int FramesPerChunk = SampleRate * ChunkMs / 1000; // 480
    private const int FloatsPerChunk = FramesPerChunk * Channels;   // 960
    private const int BytesPerChunk = FloatsPerChunk * 4;           // 3840
    private const int MaxQueuedChunks = 500;                        // ~5s upper bound to prevent unbounded memory growth
    private const int WavStreamBufferSize = 65536;

    public string OutputWavPath { get; }

    public volatile bool SystemAudioMuted;
    public volatile bool MicMuted;

    private readonly bool _enableSystem;
    private readonly bool _enableMic;
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;
    private Thread? _sysThread;
    private Thread? _micThread;
    private Thread? _mixThread;

    private readonly ConcurrentQueue<float[]> _sysQueue = new();
    private readonly ConcurrentQueue<float[]> _micQueue = new();
    private int _sysQueueCount;
    private int _micQueueCount;

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    public WasapiAudioMixer(string outputWavPath, bool enableSystemAudio, bool enableMic, bool startSysMuted = false, bool startMicMuted = false)
    {
        OutputWavPath = outputWavPath;
        _enableSystem = enableSystemAudio;
        _enableMic = enableMic;
        SystemAudioMuted = startSysMuted;
        MicMuted = startMicMuted;
    }

    public void Start()
    {
        // Capture token value upfront so background threads never touch _cts after Dispose()
        var token = _cts.Token;

        if (_enableSystem)
        {
            _sysThread = new Thread(() => CaptureLoop(isLoopback: true, _sysQueue, ref _sysQueueCount, token))
            {
                IsBackground = true,
                Name = "WASAPI-Loopback"
            };
            _sysThread.SetApartmentState(ApartmentState.MTA);
            _sysThread.Start();
        }

        if (_enableMic)
        {
            _micThread = new Thread(() => CaptureLoop(isLoopback: false, _micQueue, ref _micQueueCount, token))
            {
                IsBackground = true,
                Name = "WASAPI-Mic"
            };
            _micThread.SetApartmentState(ApartmentState.MTA);
            _micThread.Start();
        }

        _mixThread = new Thread(() => MixToWavLoop(token))
        {
            IsBackground = true,
            Name = "WASAPI-Mixer"
        };
        _mixThread.Start();
    }

    public bool Stop()
    {
        try { _cts.Cancel(); } catch { }
        bool allExited = true;
        try { if (_mixThread != null && !_mixThread.Join(3000)) allExited = false; } catch { allExited = false; }
        try { if (_sysThread != null && !_sysThread.Join(800)) allExited = false; } catch { allExited = false; }
        try { if (_micThread != null && !_micThread.Join(800)) allExited = false; } catch { allExited = false; }
        return allExited;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        bool allExited = Stop();
        if (allExited)
        {
            try { _cts.Dispose(); } catch { }
        }
    }

    private sealed class FloatRingBuffer
    {
        private float[] _buffer;
        private int _head;
        private int _count;

        public int Count => _count;

        public FloatRingBuffer(int initialCapacity)
        {
            _buffer = new float[Math.Max(16, initialCapacity)];
        }

        public void Write(float[] data)
        {
            int len = data.Length;
            if (len == 0) return;
            EnsureCapacity(_count + len);
            int tail = (_head + _count) % _buffer.Length;
            int first = Math.Min(len, _buffer.Length - tail);
            Array.Copy(data, 0, _buffer, tail, first);
            if (len > first)
                Array.Copy(data, first, _buffer, 0, len - first);
            _count += len;
        }

        public void DiscardOldest(int count)
        {
            if (count <= 0) return;
            if (count >= _count)
            {
                _head = 0;
                _count = 0;
                return;
            }
            _head = (_head + count) % _buffer.Length;
            _count -= count;
        }

        public void MixAndConsume(float[] dest, int count, bool muted)
        {
            if (!muted)
            {
                int idx = _head;
                int cap = _buffer.Length;
                for (int i = 0; i < count; i++)
                {
                    dest[i] += _buffer[idx];
                    if (++idx == cap) idx = 0;
                }
            }
            DiscardOldest(count);
        }

        private void EnsureCapacity(int required)
        {
            if (required <= _buffer.Length) return;
            int newCap = _buffer.Length;
            while (newCap < required) newCap *= 2;
            var next = new float[newCap];
            if (_count > 0)
            {
                int first = Math.Min(_count, _buffer.Length - _head);
                Array.Copy(_buffer, _head, next, 0, first);
                if (_count > first)
                    Array.Copy(_buffer, 0, next, first, _count - first);
            }
            _buffer = next;
            _head = 0;
        }
    }

    private void MixToWavLoop(CancellationToken ct)
    {
        timeBeginPeriod(1);
        long dataBytesWritten = 0;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(OutputWavPath)!);
            using var fs = new FileStream(OutputWavPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, WavStreamBufferSize);

            // Write 44-byte placeholder IEEE Float32 WAV header
            WriteWavHeader(fs, 0);

            var sysBuf = new FloatRingBuffer(FloatsPerChunk * 16);
            var micBuf = new FloatRingBuffer(FloatsPerChunk * 16);
            var mixFloats = new float[FloatsPerChunk];
            var mixBytes = new byte[BytesPerChunk];

            var sw = Stopwatch.StartNew();
            long chunksWritten = 0;

            while (!ct.IsCancellationRequested)
            {
                double targetMs = (chunksWritten + 1) * (double)ChunkMs;
                double waitMs = targetMs - sw.Elapsed.TotalMilliseconds;
                if (waitMs > 1.0)
                {
                    Thread.Sleep((int)waitMs);
                    continue;
                }

                // Catch up cleanly if OS rescheduled briefly
                while (sw.Elapsed.TotalMilliseconds >= (chunksWritten + 1) * (double)ChunkMs && !ct.IsCancellationRequested)
                {
                    while (_sysQueue.TryDequeue(out var s))
                    {
                        Interlocked.Decrement(ref _sysQueueCount);
                        sysBuf.Write(s);
                    }
                    while (_micQueue.TryDequeue(out var m))
                    {
                        Interlocked.Decrement(ref _micQueueCount);
                        micBuf.Write(m);
                    }
                    if (sysBuf.Count > FloatsPerChunk * 12) sysBuf.DiscardOldest(sysBuf.Count - FloatsPerChunk * 4);
                    if (micBuf.Count > FloatsPerChunk * 12) micBuf.DiscardOldest(micBuf.Count - FloatsPerChunk * 4);

                    Array.Clear(mixFloats);

                    if (sysBuf.Count >= FloatsPerChunk)
                        sysBuf.MixAndConsume(mixFloats, FloatsPerChunk, SystemAudioMuted);

                    if (micBuf.Count >= FloatsPerChunk)
                        micBuf.MixAndConsume(mixFloats, FloatsPerChunk, MicMuted);

                    for (int i = 0; i < FloatsPerChunk; i++)
                    {
                        float v = mixFloats[i];
                        if (v > 1.0f) v = 1.0f;
                        else if (v < -1.0f) v = -1.0f;
                        mixFloats[i] = v;
                    }

                    Buffer.BlockCopy(mixFloats, 0, mixBytes, 0, BytesPerChunk);
                    fs.Write(mixBytes, 0, BytesPerChunk);
                    dataBytesWritten += BytesPerChunk;
                    chunksWritten++;
                }
            }

            // Patch final WAV header sizes
            fs.Position = 0;
            WriteWavHeader(fs, (uint)Math.Min(uint.MaxValue - 44, dataBytesWritten));
            fs.Flush();
        }
        catch
        {
            // Notify capture loops to stop immediately if disk I/O fails
            try { _cts.Cancel(); } catch { }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private static void WriteWavHeader(Stream s, uint dataSize)
    {
        using var bw = new BinaryWriter(s, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36u + dataSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16u);                           // fmt chunk size
        bw.Write((ushort)3);                     // WAVE_FORMAT_IEEE_FLOAT
        bw.Write((ushort)Channels);              // 2
        bw.Write((uint)SampleRate);              // 48000
        bw.Write((uint)(SampleRate * Channels * 4)); // byte rate
        bw.Write((ushort)(Channels * 4));        // block align
        bw.Write((ushort)32);                    // bits per sample
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);
    }

    private static void CaptureLoop(bool isLoopback, ConcurrentQueue<float[]> queue, ref int queueCount, CancellationToken ct)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;

        try
        {
            var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
            var type = Type.GetTypeFromCLSID(clsid)!;
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(type)!;

            int hr = enumerator.GetDefaultAudioEndpoint(isLoopback ? 0 : 1, 0, out device);
            if (hr != 0 || device == null) return;

            var iidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
            hr = device.Activate(ref iidAudioClient, 0x17, IntPtr.Zero, out var clientObj);
            if (hr != 0 || clientObj == null) return;
            client = (IAudioClient)clientObj;

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 3,
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = 32,
                nBlockAlign = (ushort)(Channels * 4),
                nAvgBytesPerSec = SampleRate * Channels * 4,
                cbSize = 0
            };

            const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
            const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
            const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

            uint flags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            if (isLoopback) flags |= AUDCLNT_STREAMFLAGS_LOOPBACK;

            var fmtPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
            try
            {
                Marshal.StructureToPtr(fmt, fmtPtr, false);
                hr = client.Initialize(0, flags, 1_000_000, 0, fmtPtr, IntPtr.Zero);
                if (hr != 0) return;
            }
            finally
            {
                Marshal.FreeHGlobal(fmtPtr);
            }

            var iidCapture = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
            hr = client.GetService(ref iidCapture, out var capObj);
            if (hr != 0 || capObj == null) return;
            capture = (IAudioCaptureClient)capObj;

            hr = client.Start();
            if (hr != 0) return;

            while (!ct.IsCancellationRequested)
            {
                bool gotAny = false;
                while (capture.GetNextPacketSize(out uint packetFrames) == 0 && packetFrames > 0)
                {
                    if (capture.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint bufFlags, out _, out _) == 0)
                    {
                        int floatCount = (int)numFrames * Channels;
                        var chunk = new float[floatCount];
                        if ((bufFlags & 0x2) == 0 && dataPtr != IntPtr.Zero)
                        {
                            Marshal.Copy(dataPtr, chunk, 0, floatCount);
                        }
                        while (Volatile.Read(ref queueCount) >= MaxQueuedChunks && queue.TryDequeue(out _))
                        {
                            Interlocked.Decrement(ref queueCount);
                        }
                        queue.Enqueue(chunk);
                        Interlocked.Increment(ref queueCount);
                        capture.ReleaseBuffer(numFrames);
                        gotAny = true;
                    }
                    else break;
                }
                if (!gotAny) Thread.Sleep(4);
            }

            client.Stop();
        }
        catch { }
        finally
        {
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint NumFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }
}
