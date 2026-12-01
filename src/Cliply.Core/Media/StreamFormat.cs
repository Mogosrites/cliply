using FFmpeg.AutoGen;

namespace Cliply.Core.Media;

public enum StreamKind { Video, Audio }

/// <summary>
/// Managed snapshot of an encoder's output parameters (codec, size, extradata …).
/// Lives independently of the encoder so saved snapshots stay valid after a restart.
/// </summary>
public sealed unsafe record StreamFormat
{
    public StreamKind Kind { get; init; }
    public AVCodecID CodecId { get; init; }
    public string EncoderName { get; init; } = "";
    public string Title { get; init; } = "";
    public AVRational TimeBase { get; init; }
    public byte[] ExtraData { get; init; } = [];
    public long BitRate { get; init; }
    public int Profile { get; init; }
    public int Level { get; init; }

    // video
    public int Width { get; init; }
    public int Height { get; init; }
    public int PixelFormat { get; init; }
    public AVRational FrameRate { get; init; }
    public AVColorRange ColorRange { get; init; }
    public AVColorPrimaries ColorPrimaries { get; init; }
    public AVColorTransferCharacteristic ColorTrc { get; init; }
    public AVColorSpace ColorSpace { get; init; }
    public AVChromaLocation ChromaLocation { get; init; }

    // audio
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int SampleFormat { get; init; }
    public int FrameSize { get; init; }
    public int InitialPadding { get; init; }

    public static StreamFormat FromContext(AVCodecContext* ctx, StreamKind kind, string encoderName, string title)
    {
        var extra = new byte[ctx->extradata_size];
        if (ctx->extradata_size > 0)
            new ReadOnlySpan<byte>(ctx->extradata, ctx->extradata_size).CopyTo(extra);

        return new StreamFormat
        {
            Kind = kind,
            CodecId = ctx->codec_id,
            EncoderName = encoderName,
            Title = title,
            TimeBase = ctx->time_base,
            ExtraData = extra,
            BitRate = ctx->bit_rate,
            Profile = ctx->profile,
            Level = ctx->level,
            Width = ctx->width,
            Height = ctx->height,
            PixelFormat = (int)(ctx->pix_fmt == AVPixelFormat.AV_PIX_FMT_D3D11 ? ctx->sw_pix_fmt : ctx->pix_fmt),
            FrameRate = ctx->framerate,
            ColorRange = ctx->color_range,
            ColorPrimaries = ctx->color_primaries,
            ColorTrc = ctx->color_trc,
            ColorSpace = ctx->colorspace,
            ChromaLocation = ctx->chroma_sample_location,
            SampleRate = ctx->sample_rate,
            Channels = ctx->ch_layout.nb_channels,
            SampleFormat = (int)ctx->sample_fmt,
            FrameSize = ctx->frame_size,
            InitialPadding = ctx->initial_padding,
        };
    }

    public void ApplyTo(AVCodecParameters* par)
    {
        par->codec_type = Kind == StreamKind.Video ? AVMediaType.AVMEDIA_TYPE_VIDEO : AVMediaType.AVMEDIA_TYPE_AUDIO;
        par->codec_id = CodecId;
        par->codec_tag = 0;
        par->bit_rate = BitRate;
        par->profile = Profile;
        par->level = Level;
        if (ExtraData.Length > 0)
        {
            par->extradata = (byte*)ffmpeg.av_mallocz((ulong)(ExtraData.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
            ExtraData.AsSpan().CopyTo(new Span<byte>(par->extradata, ExtraData.Length));
            par->extradata_size = ExtraData.Length;
        }

        if (Kind == StreamKind.Video)
        {
            par->width = Width;
            par->height = Height;
            par->format = PixelFormat;
            par->sample_aspect_ratio = new AVRational { num = 1, den = 1 };
            par->framerate = FrameRate;
            par->color_range = ColorRange;
            par->color_primaries = ColorPrimaries;
            par->color_trc = ColorTrc;
            par->color_space = ColorSpace;
            par->chroma_location = ChromaLocation;
            par->field_order = AVFieldOrder.AV_FIELD_PROGRESSIVE;
        }
        else
        {
            par->sample_rate = SampleRate;
            par->format = SampleFormat;
            par->frame_size = FrameSize;
            par->initial_padding = InitialPadding;
            ffmpeg.av_channel_layout_default(&par->ch_layout, Channels);
        }
    }

    public override string ToString() => Kind == StreamKind.Video
        ? $"{EncoderName} {Width}x{Height} @ {FrameRate.num}/{FrameRate.den}"
        : $"{EncoderName} {SampleRate} Hz {Channels} ch ({Title})";
}
