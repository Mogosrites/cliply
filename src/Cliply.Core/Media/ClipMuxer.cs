using Cliply.Core.Diagnostics;
using Cliply.Core.Replay;
using FFmpeg.AutoGen;

namespace Cliply.Core.Media;

public enum ClipContainer { Mp4, Mkv }

public sealed record ClipMetadata(string Title, string Game, DateTime CreatedUtc);

public sealed record ClipWriteResult(string Path, double DurationSeconds, long Bytes, int VideoFrames, int AudioPackets);

/// <summary>Writes a replay snapshot to an MP4/MKV file (stream copy, no re-encoding).</summary>
public static unsafe class ClipMuxer
{
    public static ClipWriteResult Write(ReplaySnapshot snapshot, string path, ClipContainer container, ClipMetadata meta)
    {
        string tempPath = path + ".part";
        AVFormatContext* oc = null;
        AVPacket* pkt = null;
        bool headerWritten = false;
        try
        {
            string format = container == ClipContainer.Mkv ? "matroska" : "mp4";
            FFmpegRuntime.Check(ffmpeg.avformat_alloc_output_context2(&oc, null, format, tempPath), "Ausgabedatei anlegen");

            var streams = snapshot.Streams;
            var outStreams = new AVStream*[streams.Count];
            for (int i = 0; i < streams.Count; i++)
            {
                AVStream* st = ffmpeg.avformat_new_stream(oc, null);
                if (st == null) throw new FFmpegException("avformat_new_stream fehlgeschlagen");
                streams[i].ApplyTo(st->codecpar);
                st->time_base = streams[i].TimeBase;
                if (streams[i].Kind == StreamKind.Video) st->avg_frame_rate = streams[i].FrameRate;
                if (!string.IsNullOrEmpty(streams[i].Title)) ffmpeg.av_dict_set(&st->metadata, "title", streams[i].Title, 0);
                if (streams[i].Kind == StreamKind.Audio && i > 1) st->disposition = 0; // only the first audio track is default
                else st->disposition = ffmpeg.AV_DISPOSITION_DEFAULT;
                outStreams[i] = st;
            }

            ffmpeg.av_dict_set(&oc->metadata, "title", meta.Title, 0);
            ffmpeg.av_dict_set(&oc->metadata, "comment", $"Cliply|game={meta.Game}", 0);
            ffmpeg.av_dict_set(&oc->metadata, "encoder", "Cliply", 0);
            ffmpeg.av_dict_set(&oc->metadata, "creation_time", meta.CreatedUtc.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ"), 0);

            FFmpegRuntime.Check(ffmpeg.avio_open(&oc->pb, tempPath, ffmpeg.AVIO_FLAG_WRITE), "Datei öffnen");

            AVDictionary* opts = null;
            if (container == ClipContainer.Mp4) ffmpeg.av_dict_set(&opts, "movflags", "+faststart", 0);
            int ret = ffmpeg.avformat_write_header(oc, &opts);
            ffmpeg.av_dict_free(&opts);
            FFmpegRuntime.Check(ret, "Header schreiben");
            headerWritten = true;

            // Base timestamps: the clip starts at the first video keyframe.
            long startUs = snapshot.StartTimeUs;
            var basePts = new long[streams.Count];
            for (int i = 0; i < streams.Count; i++)
            {
                var tb = streams[i].TimeBase;
                basePts[i] = (long)Math.Floor(startUs * (double)tb.den / (1_000_000.0 * tb.num));
            }
            var firstVideo = snapshot.Packets.FirstOrDefault(p => p.Stream == 0);
            if (firstVideo != null) basePts[0] = firstVideo.Pts;

            pkt = ffmpeg.av_packet_alloc();
            int videoFrames = 0, audioPackets = 0;
            var lastDts = new long[streams.Count];
            Array.Fill(lastDts, long.MinValue);

            foreach (var p in snapshot.Packets)
            {
                long pts = p.Pts - basePts[p.Stream];
                long dts = p.Dts - basePts[p.Stream];
                if (pts < 0 || dts < 0) continue;              // audio slightly before the first keyframe
                if (dts <= lastDts[p.Stream]) continue;         // safety: strictly monotonic per stream
                lastDts[p.Stream] = dts;

                pkt->data = p.Data;
                pkt->size = p.Length;
                pkt->stream_index = p.Stream;
                pkt->flags = p.IsKey ? ffmpeg.AV_PKT_FLAG_KEY : 0;
                var srcTb = streams[p.Stream].TimeBase;
                var dstTb = outStreams[p.Stream]->time_base;
                pkt->pts = ffmpeg.av_rescale_q(pts, srcTb, dstTb);
                pkt->dts = ffmpeg.av_rescale_q(dts, srcTb, dstTb);
                pkt->duration = ffmpeg.av_rescale_q(p.Duration, srcTb, dstTb);
                pkt->pos = -1;

                ret = ffmpeg.av_interleaved_write_frame(oc, pkt);
                if (ret < 0) Log.Warn("Muxer", $"Packet skipped ({FFmpegRuntime.ErrorText(ret)})");
                else if (p.Stream == 0) videoFrames++;
                else audioPackets++;
            }

            FFmpegRuntime.Check(ffmpeg.av_write_trailer(oc), "Datei abschliessen");
            headerWritten = false;
            ffmpeg.avio_closep(&oc->pb);
            ffmpeg.avformat_free_context(oc);
            oc = null;

            if (File.Exists(path)) File.Delete(path);
            File.Move(tempPath, path);
            long bytes = new FileInfo(path).Length;
            double duration = (snapshot.EndTimeUs - snapshot.StartTimeUs) / 1_000_000.0 + (streams.Count > 0 && streams[0].FrameRate.num > 0 ? streams[0].FrameRate.den / (double)streams[0].FrameRate.num : 0);
            return new ClipWriteResult(path, duration, bytes, videoFrames, audioPackets);
        }
        finally
        {
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (oc != null)
            {
                if (headerWritten) { try { ffmpeg.av_write_trailer(oc); } catch { } }
                if (oc->pb != null) ffmpeg.avio_closep(&oc->pb);
                ffmpeg.avformat_free_context(oc);
            }
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }
}
