using System.Runtime.InteropServices;
using Cliply.Core.Diagnostics;
using FFmpeg.AutoGen;

namespace Cliply.Core.Media;

public sealed class FFmpegException : Exception
{
    public int ErrorCode { get; }
    public FFmpegException(string message, int errorCode = 0) : base(message) { ErrorCode = errorCode; }
}

/// <summary>Loads the FFmpeg libraries shipped next to the executable and bridges FFmpeg logging.</summary>
public static unsafe class FFmpegRuntime
{
    public const int AVERROR_EAGAIN = -11; // AVERROR(EAGAIN) on Windows
    private static readonly object InitLock = new();
    private static av_log_set_callback_callback? _logCallback; // must stay referenced
    private static bool _initialized;

    public static string Version { get; private set; } = "?";
    public static string LibraryPath { get; private set; } = "";
    public static bool IsInitialized => _initialized;

    public static void Initialize(string? libraryDirectory = null)
    {
        lock (InitLock)
        {
            if (_initialized) return;
            string dir = libraryDirectory ?? AppContext.BaseDirectory;
            if (!File.Exists(Path.Combine(dir, "avcodec-63.dll")))
            {
                string sub = Path.Combine(dir, "ffmpeg");
                if (File.Exists(Path.Combine(sub, "avcodec-63.dll"))) dir = sub;
            }
            LibraryPath = dir;
            ffmpeg.RootPath = dir;
            try
            {
                Version = ffmpeg.av_version_info();
                uint v = ffmpeg.avcodec_version();
                Log.Info("FFmpeg", $"Loaded FFmpeg {Version} (avcodec {v >> 16}.{(v >> 8) & 0xFF}.{v & 0xFF}) from {dir}");
            }
            catch (Exception ex)
            {
                throw new FFmpegException($"FFmpeg-Bibliotheken konnten nicht geladen werden ({dir}): {ex.Message}");
            }

            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_WARNING);
            _logCallback = OnFFmpegLog;
            ffmpeg.av_log_set_callback(_logCallback);
            _initialized = true;
        }
    }

    private static void OnFFmpegLog(void* avcl, int level, string format, byte* vl)
    {
        if (level > ffmpeg.av_log_get_level()) return;
        try
        {
            const int size = 1024;
            byte* buffer = stackalloc byte[size];
            int printPrefix = 1;
            ffmpeg.av_log_format_line(avcl, level, format, vl, buffer, size, &printPrefix);
            string? line = Marshal.PtrToStringUTF8((IntPtr)buffer)?.TrimEnd('\n', '\r', ' ');
            if (string.IsNullOrWhiteSpace(line)) return;
            var lvl = level <= ffmpeg.AV_LOG_ERROR ? LogLevel.Error : level <= ffmpeg.AV_LOG_WARNING ? LogLevel.Warning : LogLevel.Debug;
            Log.Write(lvl, "ffmpeg", line);
        }
        catch
        {
            // never throw across the native boundary
        }
    }

    public static string ErrorText(int error)
    {
        const int size = 256;
        byte* buffer = stackalloc byte[size];
        ffmpeg.av_strerror(error, buffer, size);
        return Marshal.PtrToStringUTF8((IntPtr)buffer) ?? $"error {error}";
    }

    public static int Check(int result, string what)
    {
        if (result < 0) throw new FFmpegException($"{what}: {ErrorText(result)} ({result})", result);
        return result;
    }

    public static bool EncoderExists(string name) => ffmpeg.avcodec_find_encoder_by_name(name) != null;
}
