using System.Diagnostics;
using Cliply.Core.Capture;
using Cliply.Core.Diagnostics;
using Cliply.Core.Interop;
using Cliply.Core.Media;
using Cliply.Core.Replay;
using FFmpeg.AutoGen;
using Vortice.Direct3D11;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;
using Vortice.DXGI;

namespace Cliply.Core.Engine;

/// <summary>
/// The pacer: encodes the newest captured frame at a fixed frame rate on a dedicated
/// high-priority thread and feeds the packets into the replay buffer (stream 0).
/// </summary>
public sealed unsafe class VideoPipeline : IDisposable
{
    private const int StagingCount = 3;
    private readonly D3DContext _d3d;
    private readonly IFrameSource _source;
    private readonly FrameConverter _converter;
    private readonly VideoEncoder _encoder;
    private readonly ReplayBuffer _buffer;
    private readonly Timeline _timeline;
    private readonly int _fps;
    private readonly PacketHandler _onPacket;
    private readonly Action? _beforeFrame;
    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _forceKeyframe;
    private bool _wasPaused;
    private bool _haveHeader;

    // system-memory path
    private ID3D11Texture2D? _nv12Target;
    private readonly ID3D11Texture2D?[] _staging = new ID3D11Texture2D?[StagingCount];
    private readonly long[] _stagingPts = new long[StagingCount];
    private readonly bool[] _stagingValid = new bool[StagingCount];
    private int _stagingWrite;

    private long _framesEncoded, _framesSkipped;
    private double _avgEncodeMs;
    private int _consecutiveErrors;

    public VideoEncoder Encoder => _encoder;
    public int Fps => _fps;
    public long FramesEncoded => Interlocked.Read(ref _framesEncoded);
    public long FramesSkipped => Interlocked.Read(ref _framesSkipped);
    public double AverageEncodeMs => Volatile.Read(ref _avgEncodeMs);
    public Exception? Fault { get; private set; }
    public long LastHeartbeatTicks { get; private set; } = Environment.TickCount64;

    public VideoPipeline(D3DContext d3d, IFrameSource source, FrameConverter converter, VideoEncoder encoder,
        ReplayBuffer buffer, Timeline timeline, int fps, Action? beforeFrame = null)
    {
        _d3d = d3d;
        _source = source;
        _converter = converter;
        _encoder = encoder;
        _buffer = buffer;
        _timeline = timeline;
        _fps = fps;
        _beforeFrame = beforeFrame;
        _onPacket = OnPacket;

        if (!encoder.UsesD3D11)
        {
            int w = encoder.Settings.Width, h = encoder.Settings.Height;
            _nv12Target = d3d.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.NV12,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget,
            });
            for (int i = 0; i < StagingCount; i++)
            {
                _staging[i] = d3d.Device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.NV12,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
                    CPUAccessFlags = CpuAccessFlags.Read, BindFlags = BindFlags.None,
                });
            }
        }
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Cliply.VideoPacer", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public void ForceKeyframe() => _forceKeyframe = true;

    private void Run()
    {
        IntPtr mmcss = Native.EnterMmcss("Capture");
        IntPtr timer = Native.CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, Native.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, Native.TIMER_ALL_ACCESS);
        if (timer == IntPtr.Zero) timer = Native.CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 0, Native.TIMER_ALL_ACCESS);
        long frameIndex = -1;
        try
        {
            while (!_stop)
            {
                LastHeartbeatTicks = Environment.TickCount64;
                if (_timeline.IsPaused)
                {
                    _wasPaused = true;
                    Thread.Sleep(20);
                    continue;
                }
                if (_wasPaused) { _wasPaused = false; _forceKeyframe = true; }

                long nowUs = _timeline.NowUs;
                long due = nowUs * _fps / 1_000_000;
                if (frameIndex < 0) frameIndex = due;
                if (due > frameIndex)
                {
                    Interlocked.Add(ref _framesSkipped, due - frameIndex);
                    frameIndex = due;
                }
                else if (due < frameIndex)
                {
                    SleepUntil(timer, frameIndex * 1_000_000 / _fps);
                    continue;
                }

                EncodeFrame(frameIndex);
                frameIndex++;
                SleepUntil(timer, frameIndex * 1_000_000 / _fps);
            }
            DrainStaging();
            _encoder.Flush(_onPacket);
        }
        catch (Exception ex)
        {
            Fault = ex;
            Log.Error("Video", "Video pipeline stopped because of an error", ex);
        }
        finally
        {
            if (timer != IntPtr.Zero) Native.CloseHandle(timer);
            Native.LeaveMmcss(mmcss);
        }
    }

    private void SleepUntil(IntPtr timer, long dueUs)
    {
        long remaining = dueUs - _timeline.NowUs;
        if (remaining <= 0) return;
        if (timer != IntPtr.Zero)
        {
            long due = -remaining * 10; // relative, 100 ns units
            if (Native.SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                Native.WaitForSingleObject(timer, (uint)Math.Min(1000, remaining / 1000 + 50));
                return;
            }
        }
        Thread.Sleep((int)Math.Max(1, remaining / 1000));
    }

    private void EncodeFrame(long pts)
    {
        long start = Stopwatch.GetTimestamp();
        bool key = _forceKeyframe;
        _forceKeyframe = false;
        try
        {
            _beforeFrame?.Invoke();
            _source.Poll();
            if (_encoder.UsesD3D11)
            {
                AVFrame* frame = _encoder.AcquireHardwareFrame(out var texture, out int index);
                try
                {
                    lock (_d3d.Lock)
                    {
                        if (_source.TryGetLatest(out var src, out int w, out int h)) _converter.Convert(src, w, h, texture, index);
                        else _converter.Convert(null, 0, 0, texture, index);
                    }
                    _encoder.Encode(frame, pts, key, _onPacket);
                }
                finally { VideoEncoder.ReleaseFrame(frame); }
            }
            else
            {
                EncodeViaSystemMemory(pts, key);
            }
            _consecutiveErrors = 0;
            Interlocked.Increment(ref _framesEncoded);
        }
        catch (Exception ex)
        {
            _consecutiveErrors++;
            if (_consecutiveErrors == 1 || _consecutiveErrors % 60 == 0)
                Log.Warn("Video", $"Frame {pts} failed ({_consecutiveErrors}x): {ex.Message}");
            if (_consecutiveErrors >= Math.Max(30, _fps)) throw new InvalidOperationException($"Encoder fällt wiederholt aus: {ex.Message}", ex);
        }
        double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        Volatile.Write(ref _avgEncodeMs, _avgEncodeMs == 0 ? ms : _avgEncodeMs * 0.97 + ms * 0.03);
    }

    private double _tLockWait, _tConvert, _tMap, _tEncoder;
    private static double Ema(double avg, long startTicks) { double ms = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency; return avg == 0 ? ms : avg * 0.95 + ms * 0.05; }
    public string TimingInfo => $"lock {_tLockWait:F2} / convert {_tConvert:F2} / map {_tMap:F2} / encoder {_tEncoder:F2} ms";

    private void EncodeViaSystemMemory(long pts, bool key)
    {
        int write = _stagingWrite;
        long t0 = Stopwatch.GetTimestamp();
        lock (_d3d.Lock)
        {
            _tLockWait = Ema(_tLockWait, t0);
            long t1 = Stopwatch.GetTimestamp();
            if (_source.TryGetLatest(out var src, out int w, out int h)) _converter.Convert(src, w, h, _nv12Target!, 0);
            else _converter.Convert(null, 0, 0, _nv12Target!, 0);
            _d3d.Context.CopyResource(_staging[write]!, _nv12Target!);
            _tConvert = Ema(_tConvert, t1);
        }
        _stagingPts[write] = pts;
        _stagingValid[write] = true;
        _stagingWrite = (write + 1) % StagingCount;

        int read = _stagingWrite; // oldest slot (written StagingCount-1 frames ago)
        if (_stagingValid[read]) EncodeStaging(read, key);
    }

    private void EncodeStaging(int slot, bool key)
    {
        AVFrame* frame = _encoder.GetWritableSoftwareFrame();
        int width = _encoder.Settings.Width, height = _encoder.Settings.Height;
        long tm = Stopwatch.GetTimestamp();
        lock (_d3d.Lock)
        {
            _d3d.Context.Map(_staging[slot]!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mapped).CheckError();
            _tMap = Ema(_tMap, tm);
            try
            {
                byte* src = (byte*)mapped.DataPointer;
                int pitch = (int)mapped.RowPitch;
                ffmpeg.av_image_copy_plane(frame->data[0], frame->linesize[0], src, pitch, width, height);
                byte* uv = src + (long)pitch * height;
                if (_encoder.SoftwarePixelFormat == AVPixelFormat.AV_PIX_FMT_NV12)
                {
                    ffmpeg.av_image_copy_plane(frame->data[1], frame->linesize[1], uv, pitch, width, height / 2);
                }
                else
                {
                    // NV12 → YUV420P (planar) for encoders such as libx265
                    for (int y = 0; y < height / 2; y++)
                    {
                        byte* s = uv + (long)y * pitch;
                        byte* u = frame->data[1] + (long)y * frame->linesize[1];
                        byte* v = frame->data[2] + (long)y * frame->linesize[2];
                        for (int x = 0; x < width / 2; x++)
                        {
                            u[x] = s[2 * x];
                            v[x] = s[2 * x + 1];
                        }
                    }
                }
            }
            finally { _d3d.Context.Unmap(_staging[slot]!, 0); }
        }
        _stagingValid[slot] = false;
        long te = Stopwatch.GetTimestamp();
        _encoder.Encode(frame, _stagingPts[slot], key, _onPacket);
        _tEncoder = Ema(_tEncoder, te);
    }

    private void DrainStaging()
    {
        if (_encoder.UsesD3D11) return;
        for (int i = 0; i < StagingCount; i++)
        {
            int slot = (_stagingWrite + i) % StagingCount;
            if (_stagingValid[slot])
            {
                try { EncodeStaging(slot, false); } catch { }
            }
        }
    }

    private void OnPacket(AVPacket* p)
    {
        bool key = (p->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
        if (key && !_haveHeader)
        {
            // Encoders without global header (Media Foundation): take SPS/PPS from the first keyframe.
            var fmt = _encoder.Format;
            if (fmt.ExtraData.Length == 0)
            {
                var ps = ParameterSets.Extract(p->data, p->size, fmt.CodecId);
                if (ps != null)
                {
                    _buffer.UpdateStreamFormat(0, fmt with { ExtraData = ps });
                    Log.Info("Video", $"Parameter sets extracted from first keyframe ({ps.Length} bytes).");
                }
                else Log.Warn("Video", "Keyframe without parameter sets – clips may not be playable.");
            }
            _haveHeader = true;
        }
        long timeUs = p->pts * 1_000_000L / _fps;
        _buffer.Add(0, p->data, p->size, p->pts, p->dts, p->duration > 0 ? p->duration : 1, key, timeUs);
    }

    public void Stop()
    {
        _stop = true;
        if (_thread != null && !_thread.Join(3000)) Log.Warn("Video", "Pacer thread did not stop in time.");
        _thread = null;
    }

    public void Dispose()
    {
        Stop();
        _nv12Target?.Dispose();
        foreach (var s in _staging) s?.Dispose();
    }
}
