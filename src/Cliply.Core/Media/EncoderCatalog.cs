using Cliply.Core.Capture;

namespace Cliply.Core.Media;

public enum EncoderKind { Auto, AMF, NVENC, QSV, MediaFoundation, Software }
public enum VideoCodec { H264, HEVC }
public enum QualityPreset { Performance, Balanced, Quality }

public sealed record EncoderDefinition(
    EncoderKind Kind, string DisplayName, string ShortName, GpuVendor? Vendor, bool IsHardware,
    string H264Codec, string HevcCodec, bool SupportsD3D11Input)
{
    public string CodecName(VideoCodec codec) => codec == VideoCodec.H264 ? H264Codec : HevcCodec;
}

/// <summary>Known encoders, their FFmpeg names and the automatic selection order.</summary>
public static class EncoderCatalog
{
    public static readonly EncoderDefinition Amf = new(EncoderKind.AMF, "AMD AMF (Hardware)", "AMD AMF", GpuVendor.AMD, true, "h264_amf", "hevc_amf", true);
    public static readonly EncoderDefinition Nvenc = new(EncoderKind.NVENC, "NVIDIA NVENC (Hardware)", "NVENC", GpuVendor.NVIDIA, true, "h264_nvenc", "hevc_nvenc", true);
    public static readonly EncoderDefinition Qsv = new(EncoderKind.QSV, "Intel Quick Sync (Hardware)", "Quick Sync", GpuVendor.Intel, true, "h264_qsv", "hevc_qsv", false);
    public static readonly EncoderDefinition MediaFoundation = new(EncoderKind.MediaFoundation, "Windows Media Foundation (Hardware)", "Media Foundation", null, true, "h264_mf", "hevc_mf", true);
    public static readonly EncoderDefinition Software = new(EncoderKind.Software, "Software (x264 / x265, CPU)", "Software", null, false, "libx264", "libx265", false);

    public static IReadOnlyList<EncoderDefinition> All { get; } = [Amf, Nvenc, Qsv, MediaFoundation, Software];

    public static EncoderDefinition Get(EncoderKind kind) => All.First(e => e.Kind == kind);

    /// <summary>
    /// Order in which encoders are tried. The encoder of the capture GPU's vendor comes first
    /// (zero-copy capable), then Media Foundation, then other vendors, software last.
    /// </summary>
    public static IReadOnlyList<EncoderDefinition> CandidateOrder(EncoderKind requested, GpuVendor captureVendor, bool allowHardware)
    {
        var order = new List<EncoderDefinition>();
        if (requested != EncoderKind.Auto && (allowHardware || requested == EncoderKind.Software))
            order.Add(Get(requested));

        if (allowHardware)
        {
            var vendorMatch = All.FirstOrDefault(e => e.Vendor == captureVendor);
            if (vendorMatch != null) order.Add(vendorMatch);
            order.Add(MediaFoundation);
            order.AddRange(All.Where(e => e.IsHardware && e.Vendor != null));
        }
        order.Add(Software);
        return order.Distinct().ToList();
    }

    /// <summary>Recommended average bitrate (bit/s). Reference: 1440p60 H.264 = 30/40/50 Mbit/s.</summary>
    public static long RecommendedBitrate(int width, int height, int fps, VideoCodec codec, QualityPreset preset)
    {
        double baseMbps = preset switch { QualityPreset.Performance => 30, QualityPreset.Quality => 50, _ => 40 };
        double pixelScale = Math.Pow(width * (double)height / (2560.0 * 1440.0), 0.75);
        double fpsScale = Math.Pow(Math.Max(15, fps) / 60.0, 0.7);
        double mbps = baseMbps * pixelScale * fpsScale * (codec == VideoCodec.HEVC ? 0.7 : 1.0);
        return (long)Math.Round(Math.Clamp(mbps, 4, 150)) * 1_000_000L;
    }

    /// <summary>
    /// Output size for a resolution preset, keeping the source aspect ratio, never upscaling,
    /// always even, and within the codec's limits (H.264 hardware encoders: 4096 px).
    /// </summary>
    public static (int Width, int Height) OutputSize(int srcWidth, int srcHeight, int targetHeight, VideoCodec codec)
    {
        double w = srcWidth, h = srcHeight;
        if (targetHeight > 0 && h > targetHeight)
        {
            w = w * targetHeight / h;
            h = targetHeight;
        }
        double maxW = codec == VideoCodec.H264 ? 4096 : 8192;
        double maxH = codec == VideoCodec.H264 ? 2304 : 4320;
        double s = Math.Min(1.0, Math.Min(maxW / w, maxH / h));
        int ow = Math.Max(16, (int)Math.Round(w * s) & ~1);
        int oh = Math.Max(16, (int)Math.Round(h * s) & ~1);
        return (ow, oh);
    }
}
