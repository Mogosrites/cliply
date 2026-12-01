using System.Diagnostics;
using System.Runtime.InteropServices;
using Cliply.Core.Diagnostics;
using Cliply.Core.Engine;
using Cliply.Core.Interop;
using Cliply.Core.Media;
using FFmpeg.AutoGen;

namespace Cliply.Core.Audio;

/// <summary>
/// One WASAPI capture stream (loopback of an output device = system audio, or a microphone).
/// Samples are converted to 48 kHz stereo float and stored in a ring addressed by their position
/// on the shared recording timeline (derived from WASAPI's QPC timestamps). Gaps (e.g. loopback
/// delivers nothing while the system is silent) read as silence; clock drift > 30 ms is resynced.
/// The device is re-opened automatically when it disappears or the Windows default changes.
/// </summary>
public sealed unsafe class WasapiSource : IDisposable
{
    public const int SampleRate = 48000;
    private const int Capacity = SampleRate * 4;          // 4 s ring
    private const long ResyncThreshold = SampleRate * 30 / 1000;

    private readonly string _deviceId;
    private readonly bool _loopback;
    private readonly Timeline _timeline;
    private readonly float[] _ringL = new float[Capacity];
    private readonly float[] _ringR = new float[Capacity];
    private readonly object _lock = new();
    private long _writePos = -1;
    private long _validStart;
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _reinit;
    private EndpointNotifier? _notifier;
    private IMMDeviceEnumerator? _notifyEnumerator;
    private float _peak;
    private bool _loud;

    /// <summary>Diagnostics: called with (packet QPC, arrival QPC) when sound starts after silence.</summary>
    public static Action<long, long>? OnsetProbe;

    public string Name { get; }
    public string? DeviceName { get; private set; }
    public bool IsActive { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>Linear gain (1 = 100 %).</summary>
    public float Volume { get; set; } = 1f;
    /// <summary>Peak level of the last mixed block (0..1), for level meters.</summary>
    public float Peak => Volatile.Read(ref _peak);

    public WasapiSource(string name, string? deviceId, bool loopback, Timeline timeline)
    {
        Name = name;
        _deviceId = deviceId ?? "";
        _loopback = loopback;
        _timeline = timeline;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Cliply.Audio.{name}", Priority = ThreadPriority.AboveNormal };
    }

    public void Start() => _thread.Start();

    private void Run()
    {
        Native.CoInitializeEx(IntPtr.Zero, Native.COINIT_MULTITHREADED);
        IntPtr mmcss = Native.EnterMmcss("Audio");
        RegisterNotifications();
        int failures = 0;
        while (!_stop)
        {
            try
            {
                _reinit = false;
                RunDevice();
                failures = 0;
            }
            catch (Exception ex)
            {
                IsActive = false;
                LastError = ex.Message;
                if (failures++ % 10 == 0) Log.Warn("Audio", $"{Name}: {ex.Message}");
            }
            for (int i = 0; i < 20 && !_stop && !_reinit; i++) Thread.Sleep(50);
        }
        UnregisterNotifications();
        Native.LeaveMmcss(mmcss);
    }

    private void RegisterNotifications()
    {
        try
        {
            _notifyEnumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            _notifier = new EndpointNotifier();
            var flow = _loopback ? EDataFlow.Render : EDataFlow.Capture;
            _notifier.DefaultChanged += (f, role) =>
            {
                if (_deviceId.Length == 0 && f == flow && role == ERole.Console)
                {
                    Log.Info("Audio", $"{Name}: Windows default device changed – switching.");
                    _reinit = true;
                }
            };
            _notifyEnumerator.RegisterEndpointNotificationCallback(_notifier);
        }
        catch (Exception ex) { Log.Debug("Audio", $"Endpoint notifications unavailable: {ex.Message}"); }
    }

    private void UnregisterNotifications()
    {
        try { if (_notifier != null) _notifyEnumerator?.UnregisterEndpointNotificationCallback(_notifier); } catch { }
    }

    private void RunDevice()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        SwrContext* swr = null;
        IntPtr mixFormat = IntPtr.Zero;
        try
        {
            var flow = _loopback ? EDataFlow.Render : EDataFlow.Capture;
            if (_deviceId.Length > 0 && enumerator.GetDevice(_deviceId, out device) != 0)
            {
                Log.Warn("Audio", $"{Name}: selected device not available – using the Windows default.");
                device = null;
            }
            if (device == null)
            {
                int hr = enumerator.GetDefaultAudioEndpoint(flow, ERole.Console, out device);
                if (hr != 0) throw new InvalidOperationException(_loopback ? "Kein Wiedergabegerät gefunden." : "Kein Mikrofon gefunden.");
            }
            DeviceName = AudioDevices.FriendlyName(device) ?? "Audiogerät";

            Guid iid = WasapiConstants.IID_IAudioClient;
            Marshal.ThrowExceptionForHR(device.Activate(ref iid, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out object clientObj));
            client = (IAudioClient)clientObj;
            Marshal.ThrowExceptionForHR(client.GetMixFormat(out mixFormat));
            var fmt = ParseFormat(mixFormat);
            swr = CreateResampler(fmt);

            uint flags = _loopback ? WasapiConstants.AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
            Marshal.ThrowExceptionForHR(client.Initialize(WasapiConstants.AUDCLNT_SHAREMODE_SHARED, flags, 2_000_000, 0, mixFormat, IntPtr.Zero));
            Guid ciid = WasapiConstants.IID_IAudioCaptureClient;
            Marshal.ThrowExceptionForHR(client.GetService(ref ciid, out object captureObj));
            capture = (IAudioCaptureClient)captureObj;
            Marshal.ThrowExceptionForHR(client.Start());
            IsActive = true;
            LastError = null;
            Log.Info("Audio", $"{Name}: capturing '{DeviceName}' ({fmt.Rate} Hz, {fmt.Channels} ch, {fmt.Format})");

            var outL = new float[16384];
            var outR = new float[16384];
            byte[] zeros = [];
            while (!_stop && !_reinit)
            {
                int hr = capture.GetNextPacketSize(out uint packet);
                if (hr == WasapiConstants.AUDCLNT_E_DEVICE_INVALIDATED) { Log.Info("Audio", $"{Name}: device invalidated – reopening."); break; }
                Marshal.ThrowExceptionForHR(hr);
                while (packet > 0)
                {
                    Marshal.ThrowExceptionForHR(capture.GetBuffer(out IntPtr data, out uint frames, out uint bufFlags, out _, out ulong qpc));
                    try
                    {
                        if (frames > 0)
                        {
                            IntPtr input = data;
                            if ((bufFlags & WasapiConstants.AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                            {
                                int bytes = (int)frames * fmt.BlockAlign;
                                if (zeros.Length < bytes) zeros = new byte[bytes];
                                fixed (byte* z = zeros) Convert(swr, (IntPtr)z, (int)frames, qpc, outL, outR);
                            }
                            else Convert(swr, input, (int)frames, qpc, outL, outR);
                        }
                    }
                    finally { capture.ReleaseBuffer(frames); }
                    Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out packet));
                }
                Thread.Sleep(5);
            }
            client.Stop();
        }
        finally
        {
            IsActive = false;
            if (mixFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormat);
            if (swr != null) ffmpeg.swr_free(&swr);
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (device != null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
            lock (_lock) _writePos = -1;
        }
    }

    private readonly record struct WaveFormat(int Rate, int Channels, int Bits, int BlockAlign, AVSampleFormat Format);

    private static WaveFormat ParseFormat(IntPtr p)
    {
        ushort tag = (ushort)Marshal.ReadInt16(p, 0);
        int channels = Marshal.ReadInt16(p, 2);
        int rate = Marshal.ReadInt32(p, 4);
        int blockAlign = Marshal.ReadInt16(p, 12);
        int bits = Marshal.ReadInt16(p, 14);
        bool isFloat = tag == 3;
        if (tag == 0xFFFE)
        {
            var sub = Marshal.PtrToStructure<Guid>(p + 24);
            isFloat = sub == WasapiConstants.SubtypeFloat;
            if (!isFloat && sub != WasapiConstants.SubtypePcm) throw new NotSupportedException($"Audioformat {sub} wird nicht unterstützt.");
        }
        var format = isFloat && bits == 32 ? AVSampleFormat.AV_SAMPLE_FMT_FLT
            : !isFloat && bits == 16 ? AVSampleFormat.AV_SAMPLE_FMT_S16
            : !isFloat && bits == 32 ? AVSampleFormat.AV_SAMPLE_FMT_S32
            : throw new NotSupportedException($"Audioformat mit {bits} Bit wird nicht unterstützt.");
        return new WaveFormat(rate, channels, bits, blockAlign, format);
    }

    private static SwrContext* CreateResampler(WaveFormat f)
    {
        AVChannelLayout inLayout, outLayout;
        ffmpeg.av_channel_layout_default(&inLayout, f.Channels);
        ffmpeg.av_channel_layout_default(&outLayout, 2);
        SwrContext* swr = null;
        FFmpegRuntime.Check(ffmpeg.swr_alloc_set_opts2(&swr, &outLayout, AVSampleFormat.AV_SAMPLE_FMT_FLTP, SampleRate,
            &inLayout, f.Format, f.Rate, 0, null), "swr_alloc_set_opts2");
        FFmpegRuntime.Check(ffmpeg.swr_init(swr), "swr_init");
        ffmpeg.av_channel_layout_uninit(&inLayout);
        ffmpeg.av_channel_layout_uninit(&outLayout);
        return swr;
    }

    private void Convert(SwrContext* swr, IntPtr input, int frames, ulong qpc100ns, float[] outL, float[] outR)
    {
        if (_timeline.IsPaused) { lock (_lock) _writePos = -1; return; }
        int maxOut = Math.Min(outL.Length, (int)ffmpeg.swr_get_out_samples(swr, frames));
        int produced;
        fixed (float* l = outL)
        fixed (float* r = outR)
        {
            byte** outPtrs = stackalloc byte*[2];
            outPtrs[0] = (byte*)l;
            outPtrs[1] = (byte*)r;
            byte** inPtrs = stackalloc byte*[1];
            inPtrs[0] = (byte*)input;
            produced = ffmpeg.swr_convert(swr, outPtrs, maxOut, inPtrs, frames);
        }
        if (produced <= 0) return;

        long qpcTicks = (long)(qpc100ns * (double)Stopwatch.Frequency / 10_000_000.0);
        long pos = _timeline.QpcToUs(qpcTicks) * SampleRate / 1_000_000;
        if (OnsetProbe != null)
        {
            float peak = 0;
            for (int i = 0; i < produced; i++) peak = Math.Max(peak, Math.Abs(outL[i]));
            if (peak > 0.05f && !_loud) OnsetProbe(qpcTicks, Stopwatch.GetTimestamp());
            _loud = peak > 0.05f;
        }
        Write(pos, outL, outR, produced);
    }

    private void Write(long pos, float[] l, float[] r, int count)
    {
        lock (_lock)
        {
            if (_writePos < 0 || Math.Abs(pos - _writePos) > ResyncThreshold)
            {
                if (_writePos >= 0) Log.Debug("Audio", $"{Name}: resync by {(pos - _writePos) * 1000 / SampleRate} ms");
                _writePos = pos;
                _validStart = pos;
            }
            for (int i = 0; i < count; i++)
            {
                int idx = (int)(((_writePos + i) % Capacity + Capacity) % Capacity);
                _ringL[idx] = l[i];
                _ringR[idx] = r[i];
            }
            _writePos += count;
        }
    }

    /// <summary>Reads samples for [pos, pos+count) with gain applied; missing data is silence. Returns the peak.</summary>
    public float Read(long pos, int count, float[] l, float[] r)
    {
        float gain = Volume, peak = 0;
        lock (_lock)
        {
            long end = _writePos;
            long start = Math.Max(_validStart, end - Capacity);
            for (int i = 0; i < count; i++)
            {
                long p = pos + i;
                if (_writePos >= 0 && p >= start && p < end)
                {
                    int idx = (int)((p % Capacity + Capacity) % Capacity);
                    float a = _ringL[idx] * gain, b = _ringR[idx] * gain;
                    l[i] = a; r[i] = b;
                    float m = Math.Max(Math.Abs(a), Math.Abs(b));
                    if (m > peak) peak = m;
                }
                else { l[i] = 0; r[i] = 0; }
            }
        }
        Volatile.Write(ref _peak, Math.Min(1f, peak));
        return peak;
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive && !_thread.Join(3000)) Log.Warn("Audio", $"{Name}: capture thread did not stop in time.");
    }
}
