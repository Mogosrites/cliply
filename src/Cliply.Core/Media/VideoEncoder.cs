using System.Runtime.InteropServices;
using Cliply.Core.Capture;
using Cliply.Core.Diagnostics;
using FFmpeg.AutoGen;
using Vortice.Direct3D11;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace Cliply.Core.Media;

public sealed record VideoEncoderSettings(
    EncoderDefinition Encoder, VideoCodec Codec, int Width, int Height, int Fps,
    long Bitrate, QualityPreset Preset, bool UseD3D11)
{
    public override string ToString()
        => $"{Encoder.CodecName(Codec)} {Width}x{Height}@{Fps} {Bitrate / 1_000_000} Mbit/s {Preset} ({(UseD3D11 ? "D3D11 zero-copy" : "system memory")})";
}

public unsafe delegate void PacketHandler(AVPacket* packet);

/// <summary>
/// FFmpeg video encoder wrapper. Two input paths:
///  * D3D11: NV12 GPU textures from an FFmpeg hardware frame pool (zero copy; AMF, NVENC, Media Foundation)
///  * System memory: NV12 AVFrame filled from a staging texture (QSV, x264/x265, fallback)
/// Not thread-safe – used by the pacer thread only.
/// </summary>
public sealed unsafe class VideoEncoder : IDisposable
{
    private AVCodecContext* _ctx;
    private AVPacket* _packet;
    private AVFrame* _swFrame;
    private AVBufferRef* _hwDevice;
    private AVBufferRef* _hwFrames;
    private readonly Dictionary<IntPtr, ID3D11Texture2D> _textureWrappers = new();
    private bool _disposed;

    public VideoEncoderSettings Settings { get; }
    public string CodecName { get; }
    public bool UsesD3D11 => Settings.UseD3D11;
    public StreamFormat Format { get; private set; } = null!;
    public AVPixelFormat SoftwarePixelFormat { get; private set; } = AVPixelFormat.AV_PIX_FMT_NV12;
    public bool HasGlobalHeader => Format.ExtraData.Length > 0;
    public AVRational TimeBase => _ctx->time_base;
    public long FramesSubmitted { get; private set; }
    public long PacketsProduced { get; private set; }

    private VideoEncoder(VideoEncoderSettings settings)
    {
        Settings = settings;
        CodecName = settings.Encoder.CodecName(settings.Codec);
    }

    public static VideoEncoder Open(VideoEncoderSettings settings, D3DContext? d3d)
    {
        var encoder = new VideoEncoder(settings);
        try
        {
            encoder.Initialize(d3d);
            return encoder;
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
    }

    private void Initialize(D3DContext? d3d)
    {
        AVCodec* codec = ffmpeg.avcodec_find_encoder_by_name(CodecName);
        if (codec == null) throw new FFmpegException($"Encoder '{CodecName}' ist in der FFmpeg-Bibliothek nicht enthalten.");

        _ctx = ffmpeg.avcodec_alloc_context3(codec);
        if (_ctx == null) throw new FFmpegException("avcodec_alloc_context3 fehlgeschlagen");

        var s = Settings;
        _ctx->width = s.Width;
        _ctx->height = s.Height;
        _ctx->time_base = new AVRational { num = 1, den = s.Fps };
        _ctx->framerate = new AVRational { num = s.Fps, den = 1 };
        _ctx->sample_aspect_ratio = new AVRational { num = 1, den = 1 };
        _ctx->bit_rate = s.Bitrate;
        _ctx->rc_max_rate = s.Bitrate * 3 / 2;
        _ctx->rc_buffer_size = (int)Math.Min(int.MaxValue, s.Bitrate * 2);
        _ctx->gop_size = s.Fps;           // one keyframe per second → precise clip starts
        _ctx->keyint_min = s.Fps;
        _ctx->max_b_frames = 0;           // no reordering: simpler, lower latency, dts == pts
        _ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        _ctx->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        _ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
        _ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
        _ctx->colorspace = AVColorSpace.AVCOL_SPC_BT709;
        _ctx->chroma_sample_location = AVChromaLocation.AVCHROMA_LOC_LEFT;
        if (!s.Encoder.IsHardware) _ctx->thread_count = 0;

        if (s.UseD3D11)
        {
            if (d3d == null) throw new ArgumentNullException(nameof(d3d));
            SetupD3D11(d3d);
        }
        else
        {
            // libx265 only accepts planar YUV; everything else takes NV12 directly.
            SoftwarePixelFormat = CodecName == "libx265" ? AVPixelFormat.AV_PIX_FMT_YUV420P : AVPixelFormat.AV_PIX_FMT_NV12;
            _ctx->pix_fmt = SoftwarePixelFormat;
        }

        ApplyPrivateOptions();

        int ret = ffmpeg.avcodec_open2(_ctx, codec, null);
        FFmpegRuntime.Check(ret, $"{CodecName} konnte nicht geöffnet werden");

        _packet = ffmpeg.av_packet_alloc();
        if (!s.UseD3D11)
        {
            _swFrame = ffmpeg.av_frame_alloc();
            _swFrame->format = (int)SoftwarePixelFormat;
            _swFrame->width = s.Width;
            _swFrame->height = s.Height;
            FFmpegRuntime.Check(ffmpeg.av_frame_get_buffer(_swFrame, 64), "av_frame_get_buffer");
        }

        Format = StreamFormat.FromContext(_ctx, StreamKind.Video, CodecName, "Video");
        if (Format.ExtraData.Length == 0)
            Log.Warn("Encoder", $"{CodecName} delivered no global header (extradata) – MP4 header will be derived from the first keyframe.");
        Log.Info("Encoder", $"Opened {s}");
    }

    private void SetupD3D11(D3DContext d3d)
    {
        _hwDevice = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
        if (_hwDevice == null) throw new FFmpegException("av_hwdevice_ctx_alloc(D3D11VA) fehlgeschlagen");
        var deviceCtx = (AVHWDeviceContext*)_hwDevice->data;
        var d3dDeviceCtx = (AVD3D11VADeviceContext*)deviceCtx->hwctx;
        Marshal.AddRef(d3d.Device.NativePointer); // released by FFmpeg when the device context is freed
        d3dDeviceCtx->device = (FFmpeg.AutoGen.ID3D11Device*)d3d.Device.NativePointer;
        FFmpegRuntime.Check(ffmpeg.av_hwdevice_ctx_init(_hwDevice), "D3D11VA-Gerät initialisieren");

        _hwFrames = ffmpeg.av_hwframe_ctx_alloc(_hwDevice);
        if (_hwFrames == null) throw new FFmpegException("av_hwframe_ctx_alloc fehlgeschlagen");
        var frames = (AVHWFramesContext*)_hwFrames->data;
        frames->format = AVPixelFormat.AV_PIX_FMT_D3D11;
        frames->sw_format = AVPixelFormat.AV_PIX_FMT_NV12;
        frames->width = Settings.Width;
        frames->height = Settings.Height;
        frames->initial_pool_size = 0; // dynamic pool: textures are created on demand and recycled
        var d3dFrames = (AVD3D11VAFramesContext*)frames->hwctx;
        d3dFrames->BindFlags = (uint)BindFlags.RenderTarget;
        d3dFrames->MiscFlags = 0;
        FFmpegRuntime.Check(ffmpeg.av_hwframe_ctx_init(_hwFrames), "D3D11-Framepool initialisieren");

        _ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_D3D11;
        _ctx->sw_pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
        _ctx->hw_frames_ctx = ffmpeg.av_buffer_ref(_hwFrames);
        _ctx->hw_device_ctx = ffmpeg.av_buffer_ref(_hwDevice);
    }

    private void ApplyPrivateOptions()
    {
        bool h264 = Settings.Codec == VideoCodec.H264;
        var p = Settings.Preset;
        switch (Settings.Encoder.Kind)
        {
            case EncoderKind.AMF:
                SetOption("usage", "transcoding");
                SetOption("quality", p switch { QualityPreset.Performance => "speed", QualityPreset.Quality => "quality", _ => "balanced" });
                SetOption("rc", "vbr_peak");
                if (p != QualityPreset.Performance) SetOption("vbaq", "1");
                if (h264) SetOption("profile", "high");
                break;
            case EncoderKind.NVENC:
                SetOption("preset", p switch { QualityPreset.Performance => "p2", QualityPreset.Quality => "p5", _ => "p4" });
                SetOption("tune", "hq");
                SetOption("rc", "vbr");
                SetOption("forced-idr", "1");
                if (p != QualityPreset.Performance) SetOption("spatial-aq", "1");
                if (p == QualityPreset.Quality) SetOption("multipass", "qres");
                SetOption("profile", h264 ? "high" : "main");
                break;
            case EncoderKind.QSV:
                SetOption("preset", p switch { QualityPreset.Performance => "veryfast", QualityPreset.Quality => "medium", _ => "faster" });
                SetOption("look_ahead", "0");
                if (h264) SetOption("profile", "high");
                break;
            case EncoderKind.MediaFoundation:
                SetOption("hw_encoding", "1");
                SetOption("rate_control", "u_vbr");
                _ctx->profile = h264 ? ffmpeg.AV_PROFILE_H264_HIGH : ffmpeg.AV_PROFILE_HEVC_MAIN;
                break;
            case EncoderKind.Software:
                SetOption("preset", p switch { QualityPreset.Performance => "ultrafast", QualityPreset.Quality => "veryfast", _ => "superfast" });
                if (h264)
                {
                    SetOption("profile", "high");
                    SetOption("x264-params", "rc-lookahead=10:sync-lookahead=0");
                }
                else
                {
                    SetOption("x265-params", "rc-lookahead=10:bframes=0:log-level=error");
                }
                break;
        }
    }

    private void SetOption(string key, string value)
    {
        int r = ffmpeg.av_opt_set(_ctx->priv_data, key, value, 0);
        if (r < 0) Log.Debug("Encoder", $"{CodecName}: option {key}={value} not applied ({FFmpegRuntime.ErrorText(r)})");
    }

    // ------------------------------------------------------------------ D3D11 path

    /// <summary>Gets a pooled NV12 GPU frame. The caller must free it with <see cref="ReleaseFrame"/> after encoding.</summary>
    public AVFrame* AcquireHardwareFrame(out ID3D11Texture2D texture, out int arrayIndex)
    {
        AVFrame* frame = ffmpeg.av_frame_alloc();
        int ret = ffmpeg.av_hwframe_get_buffer(_hwFrames, frame, 0);
        if (ret < 0)
        {
            ffmpeg.av_frame_free(&frame);
            FFmpegRuntime.Check(ret, "av_hwframe_get_buffer");
        }
        IntPtr native = (IntPtr)frame->data[0];
        arrayIndex = (int)(long)frame->data[1];
        if (!_textureWrappers.TryGetValue(native, out var wrapper))
        {
            Marshal.AddRef(native);
            wrapper = new ID3D11Texture2D(native);
            _textureWrappers[native] = wrapper;
        }
        texture = wrapper;
        return frame;
    }

    public static void ReleaseFrame(AVFrame* frame) => ffmpeg.av_frame_free(&frame);

    // ------------------------------------------------------------------ system memory path

    /// <summary>NV12 frame in system memory, made writable (the encoder may still reference the previous one).</summary>
    public AVFrame* GetWritableSoftwareFrame()
    {
        FFmpegRuntime.Check(ffmpeg.av_frame_make_writable(_swFrame), "av_frame_make_writable");
        return _swFrame;
    }

    public AVFrame* SoftwareFrame => _swFrame;

    // ------------------------------------------------------------------ encoding

    public void Encode(AVFrame* frame, long pts, bool forceKeyframe, PacketHandler handler)
    {
        frame->pts = pts;
        frame->pict_type = forceKeyframe ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
        Send(frame, handler);
        FramesSubmitted++;
    }

    public void Flush(PacketHandler handler)
    {
        try { Send(null, handler); }
        catch (Exception ex) { Log.Debug("Encoder", $"Flush: {ex.Message}"); }
    }

    private void Send(AVFrame* frame, PacketHandler handler)
    {
        int ret = ffmpeg.avcodec_send_frame(_ctx, frame);
        if (ret == FFmpegRuntime.AVERROR_EAGAIN)
        {
            Drain(handler);
            ret = ffmpeg.avcodec_send_frame(_ctx, frame);
        }
        if (ret < 0 && ret != ffmpeg.AVERROR_EOF) FFmpegRuntime.Check(ret, $"{CodecName}: avcodec_send_frame");
        Drain(handler);
    }

    private void Drain(PacketHandler handler)
    {
        while (true)
        {
            int ret = ffmpeg.avcodec_receive_packet(_ctx, _packet);
            if (ret == FFmpegRuntime.AVERROR_EAGAIN || ret == ffmpeg.AVERROR_EOF) return;
            FFmpegRuntime.Check(ret, $"{CodecName}: avcodec_receive_packet");
            if (_packet->dts == ffmpeg.AV_NOPTS_VALUE) _packet->dts = _packet->pts;
            PacketsProduced++;
            try { handler(_packet); }
            finally { ffmpeg.av_packet_unref(_packet); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var w in _textureWrappers.Values) w.Dispose();
        _textureWrappers.Clear();
        if (_packet != null) { var p = _packet; ffmpeg.av_packet_free(&p); _packet = null; }
        if (_swFrame != null) { var f = _swFrame; ffmpeg.av_frame_free(&f); _swFrame = null; }
        if (_ctx != null) { var c = _ctx; ffmpeg.avcodec_free_context(&c); _ctx = null; }
        if (_hwFrames != null) { var b = _hwFrames; ffmpeg.av_buffer_unref(&b); _hwFrames = null; }
        if (_hwDevice != null) { var b = _hwDevice; ffmpeg.av_buffer_unref(&b); _hwDevice = null; }
    }
}
