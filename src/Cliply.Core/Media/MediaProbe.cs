using System.Runtime.InteropServices;
using Cliply.Core.Diagnostics;
using FFmpeg.AutoGen;

namespace Cliply.Core.Media;

public sealed record MediaInfo(
    double DurationSeconds, int Width, int Height, double Fps, string VideoCodec, int AudioTracks,
    string? Title, string? Comment, DateTime? CreationTimeUtc);

/// <summary>Reads clip metadata (from the container header – fast, no decoding) and creates thumbnails.</summary>
public static unsafe class MediaProbe
{
    public static MediaInfo? Probe(string path)
    {
        AVFormatContext* fmt = null;
        try
        {
            if (ffmpeg.avformat_open_input(&fmt, path, null, null) < 0) return null;
            double duration = fmt->duration > 0 ? fmt->duration / (double)ffmpeg.AV_TIME_BASE : 0;
            int w = 0, h = 0, audio = 0;
            double fps = 0;
            string codec = "";
            for (int i = 0; i < fmt->nb_streams; i++)
            {
                AVStream* st = fmt->streams[i];
                var par = st->codecpar;
                if (par->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && w == 0)
                {
                    w = par->width;
                    h = par->height;
                    var rate = st->avg_frame_rate.num > 0 ? st->avg_frame_rate : st->r_frame_rate;
                    fps = rate.den > 0 ? rate.num / (double)rate.den : 0;
                    codec = par->codec_id switch
                    {
                        AVCodecID.AV_CODEC_ID_H264 => "H.264",
                        AVCodecID.AV_CODEC_ID_HEVC => "H.265",
                        AVCodecID.AV_CODEC_ID_AV1 => "AV1",
                        _ => ffmpeg.avcodec_get_name(par->codec_id) ?? "?",
                    };
                    if (duration <= 0 && st->duration > 0) duration = st->duration * ffmpeg.av_q2d(st->time_base);
                }
                else if (par->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO) audio++;
            }
            string? title = Tag(fmt->metadata, "title");
            string? comment = Tag(fmt->metadata, "comment");
            DateTime? created = DateTime.TryParse(Tag(fmt->metadata, "creation_time"), null,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var c) ? c : null;
            return new MediaInfo(duration, w, h, fps, codec, audio, title, comment, created);
        }
        catch (Exception ex)
        {
            Log.Debug("Probe", $"{Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
        finally
        {
            if (fmt != null) ffmpeg.avformat_close_input(&fmt);
        }
    }

    private static string? Tag(AVDictionary* dict, string key)
    {
        var e = ffmpeg.av_dict_get(dict, key, null, 0);
        return e == null ? null : Marshal.PtrToStringUTF8((IntPtr)e->value);
    }

    /// <summary>Decodes one frame (≈1 s into the clip) and writes it as JPEG.</summary>
    public static bool CreateThumbnail(string videoPath, string jpegPath, int targetWidth = 400)
    {
        AVFormatContext* fmt = null;
        AVCodecContext* dec = null;
        AVPacket* pkt = null;
        AVFrame* frame = null;
        AVFrame* rgb = null;
        SwsContext* sws = null;
        AVCodecContext* jpeg = null;
        try
        {
            if (ffmpeg.avformat_open_input(&fmt, videoPath, null, null) < 0) return false;
            int vs = ffmpeg.av_find_best_stream(fmt, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (vs < 0) return false;
            AVStream* st = fmt->streams[vs];
            AVCodec* codec = ffmpeg.avcodec_find_decoder(st->codecpar->codec_id);
            if (codec == null) return false;
            dec = ffmpeg.avcodec_alloc_context3(codec);
            ffmpeg.avcodec_parameters_to_context(dec, st->codecpar);
            dec->thread_count = 2;
            if (ffmpeg.avcodec_open2(dec, codec, null) < 0) return false;

            double duration = fmt->duration > 0 ? fmt->duration / (double)ffmpeg.AV_TIME_BASE : 0;
            if (duration > 3)
            {
                long ts = (long)(1.0 / ffmpeg.av_q2d(st->time_base));
                ffmpeg.av_seek_frame(fmt, vs, ts, ffmpeg.AVSEEK_FLAG_BACKWARD);
            }

            pkt = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            bool got = false;
            for (int guard = 0; guard < 600 && !got; guard++)
            {
                int r = ffmpeg.av_read_frame(fmt, pkt);
                if (r < 0) { ffmpeg.avcodec_send_packet(dec, null); }
                else if (pkt->stream_index != vs) { ffmpeg.av_packet_unref(pkt); continue; }
                else { ffmpeg.avcodec_send_packet(dec, pkt); ffmpeg.av_packet_unref(pkt); }
                if (ffmpeg.avcodec_receive_frame(dec, frame) == 0) got = true;
                else if (r < 0) break;
            }
            if (!got) return false;

            int tw = Math.Min(targetWidth, frame->width) & ~1;
            int th = Math.Max(2, (int)Math.Round(tw * frame->height / (double)frame->width) & ~1);
            rgb = ffmpeg.av_frame_alloc();
            rgb->format = (int)AVPixelFormat.AV_PIX_FMT_YUVJ420P;
            rgb->width = tw;
            rgb->height = th;
            ffmpeg.av_frame_get_buffer(rgb, 32);
            sws = ffmpeg.sws_getContext(frame->width, frame->height, (AVPixelFormat)frame->format, tw, th,
                AVPixelFormat.AV_PIX_FMT_YUVJ420P, (int)SwsFlags.SWS_AREA, null, null, null);
            if (sws == null) return false;
            ffmpeg.sws_scale(sws, frame->data, frame->linesize, 0, frame->height, rgb->data, rgb->linesize);

            AVCodec* mjpeg = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_MJPEG);
            jpeg = ffmpeg.avcodec_alloc_context3(mjpeg);
            jpeg->width = tw;
            jpeg->height = th;
            jpeg->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUVJ420P;
            jpeg->time_base = new AVRational { num = 1, den = 25 };
            jpeg->flags |= ffmpeg.AV_CODEC_FLAG_QSCALE;
            jpeg->global_quality = ffmpeg.FF_QP2LAMBDA * 3;
            if (ffmpeg.avcodec_open2(jpeg, mjpeg, null) < 0) return false;
            rgb->pts = 0;
            rgb->quality = jpeg->global_quality;
            if (ffmpeg.avcodec_send_frame(jpeg, rgb) < 0) return false;
            if (ffmpeg.avcodec_receive_packet(jpeg, pkt) < 0) return false;

            Directory.CreateDirectory(Path.GetDirectoryName(jpegPath)!);
            using (var fs = new FileStream(jpegPath + ".tmp", FileMode.Create, FileAccess.Write))
                fs.Write(new ReadOnlySpan<byte>(pkt->data, pkt->size));
            File.Move(jpegPath + ".tmp", jpegPath, overwrite: true);
            ffmpeg.av_packet_unref(pkt);
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug("Thumbnail", $"{Path.GetFileName(videoPath)}: {ex.Message}");
            return false;
        }
        finally
        {
            if (jpeg != null) ffmpeg.avcodec_free_context(&jpeg);
            if (sws != null) ffmpeg.sws_freeContext(sws);
            if (rgb != null) ffmpeg.av_frame_free(&rgb);
            if (frame != null) ffmpeg.av_frame_free(&frame);
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (dec != null) ffmpeg.avcodec_free_context(&dec);
            if (fmt != null) ffmpeg.avformat_close_input(&fmt);
        }
    }
}
