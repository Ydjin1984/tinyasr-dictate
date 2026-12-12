using System.Runtime.InteropServices;

namespace TinyDictate;

/// <summary>
/// Microphone capture through winmm <c>waveIn</c>: 16 kHz mono PCM16, which is exactly what the
/// tinyasr engine expects. No NuGet dependency, no WASAPI interop; buffers are recycled in the
/// waveIn callback and copied into a memory stream.
///
/// Locking rule: the waveIn callback and <see cref="Stop"/> never hold the same lock while a
/// waveIn* call runs. <c>waveInReset</c> delivers the remaining buffers synchronously, so holding the
/// lock across it would deadlock against the callback.
/// </summary>
internal sealed class AudioRecorder : IDisposable
{
    private const int SampleRate = 16000;
    private const int Channels = 1;
    private const int BitsPerSample = 16;
    private const int BufferDurationMs = 100;
    private const int BufferCount = 8;

    private const uint WimData = 0x3C0;
    private const uint CallbackFunction = 0x00030000;
    private const uint WaveMapper = 0xFFFFFFFF;

    private readonly object _sync = new();
    private readonly List<IntPtr> _headers = [];
    private readonly List<IntPtr> _buffers = [];
    private readonly System.Diagnostics.Stopwatch _clock = new();
    private IntPtr _handle = IntPtr.Zero;
    private WaveInProc? _callback;
    private MemoryStream _stream = new();
    private volatile bool _recording;
    private long _discarded;

    public bool IsRecording => _recording;

    /// <summary>Latest RMS level in [0, 1], for the overlay meter.</summary>
    public float Level { get; private set; }

    /// <summary>Recorded time since <see cref="Start"/>.</summary>
    public TimeSpan Duration { get; private set; }

    /// <summary>Bytes captured since <see cref="Start"/>, including the part already trimmed away.</summary>
    public long TotalBytes
    {
        get
        {
            lock (_sync)
            {
                return _discarded + _stream.Length;
            }
        }
    }

    /// <summary>Copy an absolute byte range out of the ring (used by the voice-activity mode).</summary>
    public byte[]? CopyRange(long fromByte, long toByte)
    {
        lock (_sync)
        {
            if (_stream.Length == 0 || toByte <= fromByte)
            {
                return null;
            }

            var buffer = _stream.GetBuffer();
            var length = (int)_stream.Length;
            var from = (int)Math.Max(0, fromByte - _discarded);
            var to = (int)Math.Min(length, toByte - _discarded);
            if (to <= from)
            {
                return null;
            }

            var result = new byte[to - from];
            Buffer.BlockCopy(buffer, from, result, 0, result.Length);
            return result;
        }
    }

    /// <summary>Drop the oldest audio, keeping the last <paramref name="keepBytes"/> bytes.</summary>
    public void TrimTo(long keepBytes)
    {
        lock (_sync)
        {
            var length = _stream.Length;
            if (keepBytes < 0 || length <= keepBytes)
            {
                return;
            }

            var buffer = _stream.GetBuffer();
            var drop = (int)(length - keepBytes);
            var kept = new byte[(int)keepBytes];
            Buffer.BlockCopy(buffer, drop, kept, 0, kept.Length);
            _stream.Dispose();
            _stream = new MemoryStream();
            _stream.Write(kept, 0, kept.Length);
            _discarded += drop;
        }
    }

    public void Start()
    {
        if (_recording)
        {
            return;
        }

        _stream = new MemoryStream();
        _discarded = 0;
        _clock.Restart();
        Level = 0;
        Duration = TimeSpan.Zero;

        var format = new WaveFormat
        {
            FormatTag = 1,
            Channels = Channels,
            SamplesPerSec = SampleRate,
            AvgBytesPerSec = SampleRate * Channels * BitsPerSample / 8,
            BlockAlign = (ushort)(Channels * BitsPerSample / 8),
            BitsPerSample = BitsPerSample,
            Size = 0,
        };

        _callback = OnWaveIn;
        var result = WaveInOpen(out _handle, WaveMapper, ref format, _callback, IntPtr.Zero, CallbackFunction);
        if (result != 0)
        {
            _handle = IntPtr.Zero;
            throw new InvalidOperationException($"waveInOpen failed: error {result}. Проверьте, что микрофон подключён и разрешён.");
        }

        var bufferSize = SampleRate * Channels * BitsPerSample / 8 * BufferDurationMs / 1000;
        var headerSize = Marshal.SizeOf<WaveHeader>();
        for (var i = 0; i < BufferCount; i++)
        {
            var data = Marshal.AllocHGlobal(bufferSize);
            _buffers.Add(data);
            var headerPtr = Marshal.AllocHGlobal(headerSize);
            var header = new WaveHeader { Data = data, BufferLength = (uint)bufferSize, Flags = 0 };
            Marshal.StructureToPtr(header, headerPtr, false);
            _headers.Add(headerPtr);
            var prepare = WaveInPrepareHeader(_handle, headerPtr, (uint)headerSize);
            if (prepare != 0)
            {
                throw new InvalidOperationException($"waveInPrepareHeader failed: error {prepare}");
            }
            WaveInAddBuffer(_handle, headerPtr, (uint)headerSize);
        }

        _recording = true;
        var start = WaveInStart(_handle);
        if (start != 0)
        {
            _recording = false;
            throw new InvalidOperationException($"waveInStart failed: error {start}");
        }
        Log.Write("recording started");
    }

    /// <summary>Stop capturing and return a canonical 16 kHz mono PCM16 WAV, or null when nothing was captured.</summary>
    public byte[]? Stop()
    {
        if (!_recording)
        {
            return null;
        }
        _recording = false;
        _clock.Stop();

        try
        {
            WaveInStop(_handle);
        }
        catch
        {
            // device may have disappeared
        }
        try
        {
            WaveInReset(_handle);
        }
        catch
        {
            // device may have disappeared
        }

        // waveInReset hands every outstanding buffer back through the callback before returning, so the
        // buffers are complete by now; a small settle keeps flaky drivers from losing the tail.
        Thread.Sleep(60);

        lock (_sync)
        {
            var headerSize = Marshal.SizeOf<WaveHeader>();
            foreach (var headerPtr in _headers)
            {
                var header = Marshal.PtrToStructure<WaveHeader>(headerPtr);
                if (header.BytesRecorded > 0)
                {
                    var data = new byte[header.BytesRecorded];
                    Marshal.Copy(header.Data, data, 0, data.Length);
                    _stream.Write(data);
                }
            }
            foreach (var headerPtr in _headers)
            {
                WaveInUnprepareHeader(_handle, headerPtr, (uint)headerSize);
                Marshal.FreeHGlobal(headerPtr);
            }
            foreach (var buffer in _buffers)
            {
                Marshal.FreeHGlobal(buffer);
            }
            _headers.Clear();
            _buffers.Clear();

            if (_handle != IntPtr.Zero)
            {
                WaveInClose(_handle);
                _handle = IntPtr.Zero;
            }

            var pcm = _stream.ToArray();
            _stream = new MemoryStream();
            _discarded = 0;
            Level = 0;
            if (pcm.Length < 320)
            {
                Log.Write($"recording too short: {pcm.Length} bytes");
                return null;
            }

            Duration = TimeSpan.FromSeconds(pcm.Length / (double)(SampleRate * Channels * BitsPerSample / 8));
            Log.Write($"recording stopped: {Duration.TotalSeconds:0.0}s, {pcm.Length} bytes");
            return BuildWavFile(pcm);
        }
    }

    public void Dispose()
    {
        try
        {
            Stop();
        }
        catch
        {
            // best effort
        }
    }

    public static byte[] BuildWavFile(byte[] pcm)
    {
        var header = new byte[44];
        var byteRate = SampleRate * Channels * BitsPerSample / 8;
        var blockAlign = Channels * BitsPerSample / 8;
        WriteAscii(header, 0, "RIFF");
        BitConverter.GetBytes(36 + pcm.Length).CopyTo(header, 4);
        WriteAscii(header, 8, "WAVE");
        WriteAscii(header, 12, "fmt ");
        BitConverter.GetBytes(16).CopyTo(header, 16);
        BitConverter.GetBytes((ushort)1).CopyTo(header, 20);
        BitConverter.GetBytes((ushort)Channels).CopyTo(header, 22);
        BitConverter.GetBytes(SampleRate).CopyTo(header, 24);
        BitConverter.GetBytes(byteRate).CopyTo(header, 28);
        BitConverter.GetBytes((ushort)blockAlign).CopyTo(header, 32);
        BitConverter.GetBytes((ushort)BitsPerSample).CopyTo(header, 34);
        WriteAscii(header, 36, "data");
        BitConverter.GetBytes(pcm.Length).CopyTo(header, 40);
        var wav = new byte[44 + pcm.Length];
        header.CopyTo(wav, 0);
        pcm.CopyTo(wav, 44);
        return wav;
    }

    private static void WriteAscii(byte[] target, int offset, string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            target[offset + i] = (byte)text[i];
        }
    }

    private void OnWaveIn(IntPtr handle, uint message, IntPtr instance, IntPtr param1, IntPtr param2)
    {
        if (message != WimData)
        {
            return;
        }
        // After Stop this callback only hands the buffer back; Stop copies whatever is left.
        if (!_recording)
        {
            return;
        }
        try
        {
            var header = Marshal.PtrToStructure<WaveHeader>(param1);
            if (header.BytesRecorded > 0)
            {
                var data = new byte[header.BytesRecorded];
                Marshal.Copy(header.Data, data, 0, data.Length);
                lock (_sync)
                {
                    _stream.Write(data);
                }
                Level = Level * 0.6f + Rms(data) * 0.4f;
                Duration = _clock.Elapsed;
            }
            if (_recording)
            {
                WaveInAddBuffer(handle, param1, (uint)Marshal.SizeOf<WaveHeader>());
            }
        }
        catch (Exception error)
        {
            Log.Write($"waveIn callback failed: {error.Message}");
        }
    }

    private static float Rms(byte[] pcm)
    {
        var samples = pcm.Length / 2;
        if (samples == 0)
        {
            return 0;
        }
        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            var value = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
            sum += (double)value * value;
        }
        return (float)Math.Sqrt(sum / samples) / 32768f;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormat
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    private delegate void WaveInProc(IntPtr handle, uint message, IntPtr instance, IntPtr param1, IntPtr param2);

    [DllImport("winmm.dll", EntryPoint = "waveInOpen", SetLastError = true)]
    private static extern int WaveInOpen(out IntPtr handle, uint device, ref WaveFormat format, WaveInProc callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll", EntryPoint = "waveInClose", SetLastError = true)]
    private static extern int WaveInClose(IntPtr handle);

    [DllImport("winmm.dll", EntryPoint = "waveInPrepareHeader", SetLastError = true)]
    private static extern int WaveInPrepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll", EntryPoint = "waveInUnprepareHeader", SetLastError = true)]
    private static extern int WaveInUnprepareHeader(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll", EntryPoint = "waveInAddBuffer", SetLastError = true)]
    private static extern int WaveInAddBuffer(IntPtr handle, IntPtr header, uint size);

    [DllImport("winmm.dll", EntryPoint = "waveInStart", SetLastError = true)]
    private static extern int WaveInStart(IntPtr handle);

    [DllImport("winmm.dll", EntryPoint = "waveInStop", SetLastError = true)]
    private static extern int WaveInStop(IntPtr handle);

    [DllImport("winmm.dll", EntryPoint = "waveInReset", SetLastError = true)]
    private static extern int WaveInReset(IntPtr handle);
}
