using System.Diagnostics;
using System.Text.Json;
using Cliply.Core.Capture;
using Cliply.Core.Diagnostics;
using Cliply.Core.Settings;
using FFmpeg.AutoGen;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace Cliply.Core.Media;

public sealed record EncoderProbeResult(
    EncoderKind Kind, VideoCodec Codec, bool ZeroCopy, bool Opened, bool Verified, string? Error, double Milliseconds)
{
    public bool Usable => Opened && Verified;
    public string Label => $"{EncoderCatalog.Get(Kind).ShortName} {(Codec == VideoCodec.H264 ? "H.264" : "H.265")}{(ZeroCopy ? " (Zero-Copy)" : "")}";
}

/// <summary>
/// Encoder self-test: encodes a known test pattern through the real GPU path (video processor →
/// encoder), decodes the result with FFmpeg and checks the colors. Catches encoders that open
/// fine but produce corrupt output on a particular GPU/driver. Results are cached per GPU and
/// FFmpeg version; paths that fail are skipped by the engine.
/// </summary>
public static unsafe class EncoderProbe
{
    private const int W = 640, H = 360, Fps = 30, Frames = 12;
    private static readonly string CacheFile = Path.Combine(SettingsStore.LocalDataDirectory, "encoder-probe.json");
    private static readonly object Lock = new();
    private static List<EncoderProbeResult>? _results;
    private static string? _key;

    private sealed record CacheData(string Key, DateTime Date, List<EncoderProbeResult> Results);

    public static IReadOnlyList<EncoderProbeResult>? Results { get { lock (Lock) return _results; } }

    /// <summary>True if this exact path was tested on this hardware and failed.</summary>
    public static bool IsKnownBroken(EncoderKind kind, VideoCodec codec, bool zeroCopy)
    {
        lock (Lock)
        {
            var r = _results?.FirstOrDefault(x => x.Kind == kind && x.Codec == codec && x.ZeroCopy == zeroCopy);
            return r != null && r.Opened && !r.Verified; // opened but produced wrong output
        }
    }

    /// <summary>Loads cached results for this GPU. Returns false if a (re)test is needed.</summary>
    public static bool LoadCached(GpuAdapterInfo adapter)
    {
        string key = KeyFor(adapter);
        try
        {
            if (File.Exists(CacheFile))
            {
                var data = JsonSerializer.Deserialize<CacheData>(File.ReadAllText(CacheFile));
                if (data != null && data.Key == key && DateTime.Now - data.Date < TimeSpan.FromDays(30))
                {
                    lock (Lock) { _results = data.Results; _key = key; }
                    return true;
                }
            }
        }
        catch (Exception ex) { Log.Debug("Probe", $"Cache ignored: {ex.Message}"); }
        return false;
    }

    private static string KeyFor(GpuAdapterInfo a) => $"{a.Name}|{a.VendorId:X4}:{a.DeviceId:X4}|{FFmpegRuntime.Version}";

    /// <summary>Tests all encoders (H.264 and H.265, zero-copy and system memory) on the given GPU.</summary>
    public static IReadOnlyList<EncoderProbeResult> Run(GpuAdapterInfo? adapter, Action<string>? progress = null)
    {
        var results = new List<EncoderProbeResult>();
        using var d3d = D3DContext.Create(adapter);
        foreach (var def in EncoderCatalog.All)
        {
            foreach (var codec in new[] { VideoCodec.H264, VideoCodec.HEVC })
            {
                bool sameGpu = def.Vendor == null || def.Vendor == d3d.Adapter.Vendor;
                var paths = def.SupportsD3D11Input && sameGpu && d3d.HasVideoProcessor ? new[] { true, false } : new[] { false };
                foreach (bool zeroCopy in paths)
                {
                    progress?.Invoke($"{def.ShortName} {codec}{(zeroCopy ? " zero-copy" : "")}");
                    var r = TestOne(d3d, def, codec, zeroCopy);
                    results.Add(r);
                    Log.Info("Probe", $"{r.Label}: {(r.Usable ? "OK" : r.Opened ? "WRONG OUTPUT" : "unavailable")} {r.Error} ({r.Milliseconds:0} ms)");
                    if (!r.Opened) break; // no need to test the second path of an unavailable encoder
                }
            }
        }
        lock (Lock) { _results = results; _key = KeyFor(d3d.Adapter); }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(new CacheData(_key!, DateTime.Now, results)));
        }
        catch { }
        return results;
    }

    private static EncoderProbeResult TestOne(D3DContext d3d, EncoderDefinition def, VideoCodec codec, bool zeroCopy)
    {
        var sw = Stopwatch.StartNew();
        VideoEncoder? enc;
        try { enc = VideoEncoder.Open(new VideoEncoderSettings(def, codec, W, H, Fps, 4_000_000, QualityPreset.Balanced, zeroCopy), d3d); }
        catch (Exception ex) { return new EncoderProbeResult(def.Kind, codec, zeroCopy, false, false, ex.Message.Split('\n')[0], sw.Elapsed.TotalMilliseconds); }

        try
        {
            var packets = new List<byte[]>();
            byte[]? firstKeyHeader = null;
            PacketHandler handler = p =>
            {
                var data = new ReadOnlySpan<byte>(p->data, p->size).ToArray();
                if (packets.Count == 0 && (p->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0 && enc.Format.ExtraData.Length == 0)
                    firstKeyHeader = ParameterSets.Extract(p->data, p->size, enc.Format.CodecId);
                packets.Add(data);
            };
            using var source = new TestPatternSource(d3d, 800, 450);
            using var converter = new FrameConverter(d3d, W, H, Fps);
            ID3D11Texture2D? rt = null, staging = null;
            try
            {
                if (!zeroCopy)
                {
                    rt = d3d.Device.CreateTexture2D(new Texture2DDescription { Width = W, Height = H, MipLevels = 1, ArraySize = 1, Format = Format.NV12, SampleDescription = new SampleDescription(1, 0), BindFlags = BindFlags.RenderTarget });
                    staging = d3d.Device.CreateTexture2D(new Texture2DDescription { Width = W, Height = H, MipLevels = 1, ArraySize = 1, Format = Format.NV12, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read });
                }
                for (int i = 0; i < Frames; i++)
                {
                    source.Advance();
                    if (zeroCopy)
                    {
                        AVFrame* f = enc.AcquireHardwareFrame(out var tex, out int idx);
                        try
                        {
                            lock (d3d.Lock) { source.TryGetLatest(out var s, out int sw2, out int sh); converter.Convert(s, sw2, sh, tex, idx); }
                            enc.Encode(f, i, i == 0, handler);
                        }
                        finally { VideoEncoder.ReleaseFrame(f); }
                    }
                    else
                    {
                        AVFrame* f = enc.GetWritableSoftwareFrame();
                        lock (d3d.Lock)
                        {
                            source.TryGetLatest(out var s, out int sw2, out int sh);
                            converter.Convert(s, sw2, sh, rt!, 0);
                            d3d.Context.CopyResource(staging!, rt!);
                            d3d.Context.Map(staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource m).CheckError();
                            try
                            {
                                byte* src = (byte*)m.DataPointer;
                                int pitch = (int)m.RowPitch;
                                ffmpeg.av_image_copy_plane(f->data[0], f->linesize[0], src, pitch, W, H);
                                byte* uv = src + (long)pitch * H;
                                if (enc.SoftwarePixelFormat == AVPixelFormat.AV_PIX_FMT_NV12)
                                    ffmpeg.av_image_copy_plane(f->data[1], f->linesize[1], uv, pitch, W, H / 2);
                                else
                                    for (int y = 0; y < H / 2; y++)
                                        for (int x = 0; x < W / 2; x++)
                                        {
                                            f->data[1][y * f->linesize[1] + x] = uv[y * pitch + 2 * x];
                                            f->data[2][y * f->linesize[2] + x] = uv[y * pitch + 2 * x + 1];
                                        }
                            }
                            finally { d3d.Context.Unmap(staging!, 0); }
                        }
                        enc.Encode(f, i, i == 0, handler);
                    }
                }
                enc.Flush(handler);
            }
            finally { rt?.Dispose(); staging?.Dispose(); }

            if (packets.Count == 0) return new EncoderProbeResult(def.Kind, codec, zeroCopy, true, false, "keine Ausgabe", sw.Elapsed.TotalMilliseconds);
            var extradata = enc.Format.ExtraData.Length > 0 ? enc.Format.ExtraData : firstKeyHeader ?? [];
            string? verifyError = VerifyDecode(enc.Format.CodecId, extradata, packets);
            return new EncoderProbeResult(def.Kind, codec, zeroCopy, true, verifyError == null, verifyError, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            return new EncoderProbeResult(def.Kind, codec, zeroCopy, true, false, ex.Message.Split('\n')[0], sw.Elapsed.TotalMilliseconds);
        }
        finally { enc.Dispose(); }
    }

    /// <summary>Decodes the packets and checks the four quadrant colors of the last frame. Returns null when correct.</summary>
    private static string? VerifyDecode(AVCodecID codecId, byte[] extradata, List<byte[]> packets)
    {
        AVCodec* codec = ffmpeg.avcodec_find_decoder(codecId);
        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
        AVPacket* pkt = ffmpeg.av_packet_alloc();
        AVFrame* frame = ffmpeg.av_frame_alloc();
        AVFrame* last = ffmpeg.av_frame_alloc();
        try
        {
            if (extradata.Length > 0)
            {
                ctx->extradata = (byte*)ffmpeg.av_mallocz((ulong)(extradata.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
                extradata.AsSpan().CopyTo(new Span<byte>(ctx->extradata, extradata.Length));
                ctx->extradata_size = extradata.Length;
            }
            if (ffmpeg.avcodec_open2(ctx, codec, null) < 0) return "Decoder nicht verfügbar";
            bool got = false;
            foreach (var data in packets.Append(null))
            {
                if (data != null)
                {
                    ffmpeg.av_new_packet(pkt, data.Length);
                    data.AsSpan().CopyTo(new Span<byte>(pkt->data, data.Length));
                    ffmpeg.avcodec_send_packet(ctx, pkt);
                    ffmpeg.av_packet_unref(pkt);
                }
                else ffmpeg.avcodec_send_packet(ctx, null);
                while (ffmpeg.avcodec_receive_frame(ctx, frame) == 0)
                {
                    ffmpeg.av_frame_unref(last);
                    ffmpeg.av_frame_move_ref(last, frame);
                    got = true;
                }
            }
            if (!got) return "nicht dekodierbar";
            if (last->width != W || last->height != H) return $"falsche Grösse {last->width}x{last->height}";

            // Compare the center of each quadrant with the expected color (BT.709 limited range).
            var expected = TestPatternSource.QuadrantColors;
            int[] cx = [W / 4, 3 * W / 4], cy = [H / 4 + H / 8, 3 * H / 4];
            for (int q = 0; q < 4; q++)
            {
                int x = cx[q % 2], y = cy[q / 2];
                var (r, g, b) = SampleRgb(last, x, y);
                var e = expected[q];
                int diff = Math.Abs(r - e.R) + Math.Abs(g - e.G) + Math.Abs(b - e.B);
                if (diff > 60) return $"Farbabweichung im Testbild (Quadrant {q + 1}: {r},{g},{b} statt {e.R},{e.G},{e.B})";
            }
            return null;
        }
        finally
        {
            ffmpeg.av_frame_free(&last);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&pkt);
            ffmpeg.avcodec_free_context(&ctx);
        }
    }

    private static (int R, int G, int B) SampleRgb(AVFrame* f, int x, int y)
    {
        double ySum = 0, uSum = 0, vSum = 0;
        int n = 0;
        bool nv12 = f->format == (int)AVPixelFormat.AV_PIX_FMT_NV12;
        for (int dy = -4; dy < 4; dy++)
            for (int dx = -4; dx < 4; dx++)
            {
                int px = x + dx, py = y + dy;
                ySum += f->data[0][py * f->linesize[0] + px];
                if (nv12)
                {
                    uSum += f->data[1][(py / 2) * f->linesize[1] + (px / 2) * 2];
                    vSum += f->data[1][(py / 2) * f->linesize[1] + (px / 2) * 2 + 1];
                }
                else
                {
                    uSum += f->data[1][(py / 2) * f->linesize[1] + px / 2];
                    vSum += f->data[2][(py / 2) * f->linesize[2] + px / 2];
                }
                n++;
            }
        double Y = (ySum / n - 16) * 255.0 / 219.0, U = (uSum / n - 128) * 255.0 / 224.0, V = (vSum / n - 128) * 255.0 / 224.0;
        int R = (int)Math.Round(Y + 1.5748 * V), G = (int)Math.Round(Y - 0.1873 * U - 0.4681 * V), B = (int)Math.Round(Y + 1.8556 * U);
        return (Math.Clamp(R, 0, 255), Math.Clamp(G, 0, 255), Math.Clamp(B, 0, 255));
    }
}
