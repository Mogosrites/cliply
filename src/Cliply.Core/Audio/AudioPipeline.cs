using Cliply.Core.Diagnostics;
using Cliply.Core.Engine;
using Cliply.Core.Interop;
using Cliply.Core.Media;
using Cliply.Core.Replay;
using Cliply.Core.Settings;
using FFmpeg.AutoGen;

namespace Cliply.Core.Audio;

/// <summary>AAC encoder (FFmpeg native) for one audio track.</summary>
public sealed unsafe class AudioEncoder : IDisposable
{
    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _packet;

    public StreamFormat Format { get; }
    public int FrameSize { get; }

    public AudioEncoder(string title, long bitrate)
    {
        AVCodec* codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
        if (codec == null) throw new FFmpegException("AAC-Encoder nicht verfügbar");
        _ctx = ffmpeg.avcodec_alloc_context3(codec);
        _ctx->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _ctx->sample_rate = WasapiSource.SampleRate;
        AVChannelLayout layout;
        ffmpeg.av_channel_layout_default(&layout, 2);
        ffmpeg.av_channel_layout_copy(&_ctx->ch_layout, &layout);
        _ctx->bit_rate = bitrate;
        _ctx->time_base = new AVRational { num = 1, den = WasapiSource.SampleRate };
        _ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        FFmpegRuntime.Check(ffmpeg.avcodec_open2(_ctx, codec, null), "AAC-Encoder öffnen");

        FrameSize = _ctx->frame_size > 0 ? _ctx->frame_size : 1024;
        _frame = ffmpeg.av_frame_alloc();
        _frame->format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _frame->nb_samples = FrameSize;
        _frame->sample_rate = WasapiSource.SampleRate;
        ffmpeg.av_channel_layout_copy(&_frame->ch_layout, &layout);
        FFmpegRuntime.Check(ffmpeg.av_frame_get_buffer(_frame, 0), "Audio-Frame");
        _packet = ffmpeg.av_packet_alloc();
        Format = StreamFormat.FromContext(_ctx, StreamKind.Audio, "aac", title);
    }

    public void Encode(float[] left, float[] right, long pts, PacketHandler handler)
    {
        FFmpegRuntime.Check(ffmpeg.av_frame_make_writable(_frame), "av_frame_make_writable");
        new ReadOnlySpan<float>(left, 0, FrameSize).CopyTo(new Span<float>(_frame->data[0], FrameSize));
        new ReadOnlySpan<float>(right, 0, FrameSize).CopyTo(new Span<float>(_frame->data[1], FrameSize));
        _frame->pts = pts;
        int ret = ffmpeg.avcodec_send_frame(_ctx, _frame);
        if (ret < 0 && ret != FFmpegRuntime.AVERROR_EAGAIN) FFmpegRuntime.Check(ret, "AAC send");
        while (ffmpeg.avcodec_receive_packet(_ctx, _packet) == 0)
        {
            try { handler(_packet); }
            finally { ffmpeg.av_packet_unref(_packet); }
        }
    }

    public void Dispose()
    {
        if (_packet != null) { var p = _packet; ffmpeg.av_packet_free(&p); _packet = null; }
        if (_frame != null) { var f = _frame; ffmpeg.av_frame_free(&f); _frame = null; }
        if (_ctx != null) { var c = _ctx; ffmpeg.avcodec_free_context(&c); _ctx = null; }
    }
}

/// <summary>
/// Mixes the system and microphone sources on the recording timeline and encodes AAC tracks:
/// either a single track (mix, or the only enabled source) or, with "separate tracks",
/// track 1 = mix, track 2 = system, track 3 = microphone.
/// Runs ~100 ms behind real time so late WASAPI packets still land in the right place.
/// </summary>
public sealed unsafe class AudioPipeline : IDisposable
{
    private const int LatencySamples = WasapiSource.SampleRate / 10;
    private readonly Timeline _timeline;
    private readonly ReplayBuffer _buffer;
    private readonly int _firstStream;
    private readonly WasapiSource? _system;
    private readonly WasapiSource? _mic;
    private readonly List<(AudioEncoder Encoder, int Source)> _tracks = []; // Source: 0 = mix, 1 = system, 2 = mic
    private readonly PacketHandler[] _handlers;
    private readonly Thread _thread;
    private volatile bool _stop;
    private long _mixPos;

    public IReadOnlyList<StreamFormat> Formats => _tracks.Select(t => t.Encoder.Format).ToList();
    public WasapiSource? SystemSource => _system;
    public WasapiSource? MicSource => _mic;
    public Exception? Fault { get; private set; }

    public AudioPipeline(AudioSettings settings, Timeline timeline, ReplayBuffer buffer, int firstStreamIndex)
    {
        _timeline = timeline;
        _buffer = buffer;
        _firstStream = firstStreamIndex;
        if (settings.SystemEnabled) _system = new WasapiSource("System", settings.SystemDeviceId, loopback: true, timeline) { Volume = settings.SystemVolume / 100f };
        if (settings.MicEnabled) _mic = new WasapiSource("Mikrofon", settings.MicDeviceId, loopback: false, timeline) { Volume = settings.MicVolume / 100f };

        if (_system != null && _mic != null)
        {
            _tracks.Add((new AudioEncoder("Mix", 192_000), 0));
            if (settings.SeparateTracks)
            {
                _tracks.Add((new AudioEncoder("System", 160_000), 1));
                _tracks.Add((new AudioEncoder("Mikrofon", 128_000), 2));
            }
        }
        else if (_system != null) _tracks.Add((new AudioEncoder("System", 192_000), 1));
        else if (_mic != null) _tracks.Add((new AudioEncoder("Mikrofon", 160_000), 2));

        _handlers = new PacketHandler[_tracks.Count];
        for (int i = 0; i < _tracks.Count; i++)
        {
            int stream = _firstStream + i;
            _handlers[i] = p => _buffer.Add(stream, p->data, p->size, p->pts, p->dts, p->duration > 0 ? p->duration : 1024, true,
                p->pts * 1_000_000L / WasapiSource.SampleRate);
        }
        _thread = new Thread(Run) { IsBackground = true, Name = "Cliply.AudioMixer", Priority = ThreadPriority.AboveNormal };
    }

    public bool HasTracks => _tracks.Count > 0;

    public void Start()
    {
        if (_tracks.Count == 0) return;
        _system?.Start();
        _mic?.Start();
        _mixPos = 0;
        _thread.Start();
    }

    public void SetVolumes(int systemPercent, int micPercent)
    {
        if (_system != null) _system.Volume = systemPercent / 100f;
        if (_mic != null) _mic.Volume = micPercent / 100f;
    }

    private void Run()
    {
        IntPtr mmcss = Native.EnterMmcss("Audio");
        int n = _tracks[0].Encoder.FrameSize;
        var sysL = new float[n]; var sysR = new float[n];
        var micL = new float[n]; var micR = new float[n];
        var mixL = new float[n]; var mixR = new float[n];
        try
        {
            while (!_stop)
            {
                Thread.Sleep(10);
                if (_timeline.IsPaused) continue;
                long target = _timeline.NowUs * WasapiSource.SampleRate / 1_000_000 - LatencySamples;
                while (_mixPos + n <= target && !_stop)
                {
                    if (_system != null) _system.Read(_mixPos, n, sysL, sysR); else { Array.Clear(sysL); Array.Clear(sysR); }
                    if (_mic != null) _mic.Read(_mixPos, n, micL, micR); else { Array.Clear(micL); Array.Clear(micR); }
                    for (int i = 0; i < n; i++)
                    {
                        mixL[i] = Math.Clamp(sysL[i] + micL[i], -1f, 1f);
                        mixR[i] = Math.Clamp(sysR[i] + micR[i], -1f, 1f);
                    }
                    for (int t = 0; t < _tracks.Count; t++)
                    {
                        var (enc, src) = _tracks[t];
                        var (l, r) = src switch { 1 => (sysL, sysR), 2 => (micL, micR), _ => (mixL, mixR) };
                        enc.Encode(l, r, _mixPos, _handlers[t]);
                    }
                    _mixPos += n;
                }
            }
        }
        catch (Exception ex)
        {
            Fault = ex;
            Log.Error("Audio", "Audio mixer stopped", ex);
        }
        finally { Native.LeaveMmcss(mmcss); }
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive) _thread.Join(2000);
        _system?.Dispose();
        _mic?.Dispose();
        foreach (var t in _tracks) t.Encoder.Dispose();
        _tracks.Clear();
    }
}
