using System.Runtime.InteropServices;
using Cliply.Core.Diagnostics;
using Cliply.Core.Interop;
using Cliply.Core.Media;
using FFmpeg.AutoGen;

namespace Cliply.Core.Audio;

/// <summary>
/// General-purpose WASAPI capture that delivers audio converted to a fixed packed format
/// (e.g. 16 kHz mono S16 for speech recognition) through a callback on the capture thread.
/// Re-opens the device automatically (device removed, Windows default changed).
/// </summary>
public sealed unsafe class CaptureStream : IDisposable
{
    public delegate void DataHandler(byte* data, int frames);

    private readonly string _deviceId;
    private readonly bool _loopback;
    private readonly int _rate, _channels;
    private readonly AVSampleFormat _format;
    private readonly int _bytesPerFrame;
    private readonly DataHandler _handler;
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _reinit;
    private EndpointNotifier? _notifier;
    private IMMDeviceEnumerator? _notifyEnumerator;

    public string Name { get; }
    public string? DeviceName { get; private set; }
    public bool IsActive { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>Peak of the latest packet (0..1).</summary>
    public float Peak { get; private set; }

    public CaptureStream(string name, string? deviceId, bool loopback, int sampleRate, int channels, AVSampleFormat format, DataHandler handler)
    {
        if (format is not (AVSampleFormat.AV_SAMPLE_FMT_S16 or AVSampleFormat.AV_SAMPLE_FMT_FLT))
            throw new ArgumentException("Only packed S16 or FLT output is supported.", nameof(format));
        Name = name;
        _deviceId = deviceId ?? "";
        _loopback = loopback;
        _rate = sampleRate;
        _channels = channels;
        _format = format;
        _bytesPerFrame = channels * (format == AVSampleFormat.AV_SAMPLE_FMT_S16 ? 2 : 4);
        _handler = handler;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Cliply.Capture.{name}", Priority = ThreadPriority.AboveNormal };
    }

    public void Start() => _thread.Start();

    private void Run()
    {
        Native.CoInitializeEx(IntPtr.Zero, Native.COINIT_MULTITHREADED);
        IntPtr mmcss = Native.EnterMmcss("Audio");
        try
        {
            _notifyEnumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            _notifier = new EndpointNotifier();
            var flow = _loopback ? EDataFlow.Render : EDataFlow.Capture;
            _notifier.DefaultChanged += (f, role) => { if (_deviceId.Length == 0 && f == flow && role == ERole.Console) _reinit = true; };
            _notifyEnumerator.RegisterEndpointNotificationCallback(_notifier);
        }
        catch (Exception ex) { Log.Debug("Audio", $"{Name}: notifications unavailable: {ex.Message}"); }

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
                LastError = ex is COMException { HResult: unchecked((int)0x80070005) }
                    ? "Windows blockiert den Mikrofonzugriff (Einstellungen → Datenschutz → Mikrofon → Desktop-Apps Zugriff erlauben)."
                    : ex.Message;
                if (failures++ % 10 == 0) Log.Warn("Audio", $"{Name}: {LastError}");
            }
            for (int i = 0; i < 20 && !_stop && !_reinit; i++) Thread.Sleep(50);
        }
        try { if (_notifier != null) _notifyEnumerator?.UnregisterEndpointNotificationCallback(_notifier); } catch { }
        Native.LeaveMmcss(mmcss);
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
            if (_deviceId.Length > 0 && enumerator.GetDevice(_deviceId, out device) != 0) device = null;
            if (device == null && enumerator.GetDefaultAudioEndpoint(flow, ERole.Console, out device) != 0)
                throw new InvalidOperationException(_loopback ? "Kein Wiedergabegerät gefunden." : "Kein Mikrofon gefunden.");
            DeviceName = AudioDevices.FriendlyName(device!) ?? "Audiogerät";

            Guid iid = WasapiConstants.IID_IAudioClient;
            Marshal.ThrowExceptionForHR(device!.Activate(ref iid, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out object clientObj));
            client = (IAudioClient)clientObj;
            Marshal.ThrowExceptionForHR(client.GetMixFormat(out mixFormat));
            var (inRate, inChannels, inFormat, blockAlign) = ParseFormat(mixFormat);

            AVChannelLayout inLayout, outLayout;
            ffmpeg.av_channel_layout_default(&inLayout, inChannels);
            ffmpeg.av_channel_layout_default(&outLayout, _channels);
            FFmpegRuntime.Check(ffmpeg.swr_alloc_set_opts2(&swr, &outLayout, _format, _rate, &inLayout, inFormat, inRate, 0, null), "swr_alloc_set_opts2");
            FFmpegRuntime.Check(ffmpeg.swr_init(swr), "swr_init");

            uint flags = _loopback ? WasapiConstants.AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
            Marshal.ThrowExceptionForHR(client.Initialize(WasapiConstants.AUDCLNT_SHAREMODE_SHARED, flags, 2_000_000, 0, mixFormat, IntPtr.Zero));
            Guid ciid = WasapiConstants.IID_IAudioCaptureClient;
            Marshal.ThrowExceptionForHR(client.GetService(ref ciid, out object captureObj));
            capture = (IAudioCaptureClient)captureObj;
            Marshal.ThrowExceptionForHR(client.Start());
            IsActive = true;
            LastError = null;
            Log.Info("Audio", $"{Name}: listening on '{DeviceName}' ({inRate} Hz → {_rate} Hz)");

            var output = new byte[_bytesPerFrame * _rate]; // 1 s of output
            byte[] zeros = [];
            while (!_stop && !_reinit)
            {
                int hr = capture.GetNextPacketSize(out uint packet);
                if (hr == WasapiConstants.AUDCLNT_E_DEVICE_INVALIDATED) break;
                Marshal.ThrowExceptionForHR(hr);
                while (packet > 0)
                {
                    Marshal.ThrowExceptionForHR(capture.GetBuffer(out IntPtr data, out uint frames, out uint bufFlags, out _, out _));
                    try
                    {
                        if (frames > 0)
                        {
                            IntPtr input = data;
                            if ((bufFlags & WasapiConstants.AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                            {
                                int bytes = (int)frames * blockAlign;
                                if (zeros.Length < bytes) zeros = new byte[bytes];
                                fixed (byte* z = zeros) Convert(swr, (IntPtr)z, (int)frames, output);
                            }
                            else Convert(swr, input, (int)frames, output);
                        }
                    }
                    finally { capture.ReleaseBuffer(frames); }
                    Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out packet));
                }
                Thread.Sleep(10);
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
        }
    }

    private void Convert(SwrContext* swr, IntPtr input, int frames, byte[] output)
    {
        int maxOut = Math.Min(output.Length / _bytesPerFrame, (int)ffmpeg.swr_get_out_samples(swr, frames));
        int produced;
        fixed (byte* o = output)
        {
            byte** outPtrs = stackalloc byte*[1];
            outPtrs[0] = o;
            byte** inPtrs = stackalloc byte*[1];
            inPtrs[0] = (byte*)input;
            produced = ffmpeg.swr_convert(swr, outPtrs, maxOut, inPtrs, frames);
            if (produced <= 0) return;
            if (_format == AVSampleFormat.AV_SAMPLE_FMT_S16)
            {
                short* s = (short*)o;
                int peak = 0;
                for (int i = 0; i < produced * _channels; i++) peak = Math.Max(peak, Math.Abs((int)s[i]));
                Peak = peak / 32768f;
            }
            _handler(o, produced);
        }
    }

    private static (int Rate, int Channels, AVSampleFormat Format, int BlockAlign) ParseFormat(IntPtr p)
    {
        ushort tag = (ushort)Marshal.ReadInt16(p, 0);
        int channels = Marshal.ReadInt16(p, 2);
        int rate = Marshal.ReadInt32(p, 4);
        int blockAlign = Marshal.ReadInt16(p, 12);
        int bits = Marshal.ReadInt16(p, 14);
        bool isFloat = tag == 3;
        if (tag == 0xFFFE) isFloat = Marshal.PtrToStructure<Guid>(p + 24) == WasapiConstants.SubtypeFloat;
        var format = isFloat && bits == 32 ? AVSampleFormat.AV_SAMPLE_FMT_FLT
            : !isFloat && bits == 16 ? AVSampleFormat.AV_SAMPLE_FMT_S16
            : !isFloat && bits == 32 ? AVSampleFormat.AV_SAMPLE_FMT_S32
            : throw new NotSupportedException($"Audioformat mit {bits} Bit wird nicht unterstützt.");
        return (rate, channels, format, blockAlign);
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive && !_thread.Join(3000)) Log.Warn("Audio", $"{Name}: capture thread did not stop in time.");
    }
}
