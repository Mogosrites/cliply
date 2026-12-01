using Cliply.Core.Audio;
using Cliply.Core.Capture;
using Cliply.Core.Diagnostics;
using Cliply.Core.Media;
using Cliply.Core.Replay;
using Cliply.Core.Settings;

namespace Cliply.Core.Engine;

/// <summary>All resources of one running recording (device, capture, encoders, threads).</summary>
internal sealed class CaptureSession : IDisposable
{
    public required D3DContext D3D { get; init; }
    public required IFrameSource Source { get; init; }
    public required FrameConverter Converter { get; init; }
    public required VideoEncoder Encoder { get; init; }
    public required VideoPipeline Pipeline { get; init; }
    public AudioPipeline? Audio { get; init; }
    public required Timeline Timeline { get; init; }
    public required string BackendName { get; init; }
    public required string SourceName { get; init; }
    public IntPtr WindowHandle { get; init; }
    public string? WaitingForWindowProcess { get; init; }
    public int Fps => Pipeline.Fps;
    public int Width => Encoder.Settings.Width;
    public int Height => Encoder.Settings.Height;
    public volatile bool SourceClosed;

    public void Start()
    {
        Audio?.Start();
        Pipeline.Start();
    }

    public void Dispose()
    {
        try { Pipeline.Stop(); } catch (Exception ex) { Log.Warn("Engine", $"Stopping video: {ex.Message}"); }
        try { Audio?.Dispose(); } catch (Exception ex) { Log.Warn("Engine", $"Stopping audio: {ex.Message}"); }
        try { Pipeline.Dispose(); } catch { }
        try { Encoder.Dispose(); } catch { }
        try { lock (D3D.Lock) Converter.Dispose(); } catch { }
        try { Source.Dispose(); } catch { }
        try { D3D.Dispose(); } catch { }
    }
}

/// <summary>Builds a <see cref="CaptureSession"/> from the settings, including all fallbacks.</summary>
internal static class CaptureSessionFactory
{
    public static CaptureSession Create(AppSettings settings, ReplayBuffer buffer, Action<string> notice)
    {
        var cap = settings.Capture;

        // ---- 1. capture target
        MonitorInfo? monitor = null;
        WindowInfo? window = null;
        string? waitingFor = null;
        if (cap.Mode == CaptureMode.Window && !string.IsNullOrWhiteSpace(cap.WindowProcess))
        {
            var windows = DisplayEnumerator.GetCapturableWindows()
                .Where(w => w.ProcessName.Equals(cap.WindowProcess, StringComparison.OrdinalIgnoreCase)).ToList();
            window = windows.FirstOrDefault(w => w.Title == cap.WindowTitle) ?? windows.FirstOrDefault();
            if (window == null)
            {
                waitingFor = cap.WindowProcess;
                notice($"Fenster „{cap.WindowProcess}“ nicht gefunden – nehme vorerst den Monitor auf. Cliply wechselt automatisch, sobald es geöffnet ist.");
            }
        }
        monitor = window != null ? DisplayEnumerator.MonitorForWindow(window.Handle) : DisplayEnumerator.FindMonitor(cap.MonitorDevice);
        monitor ??= DisplayEnumerator.FindMonitor(null) ?? throw new InvalidOperationException("Kein Monitor gefunden.");
        if (window == null && !string.IsNullOrEmpty(cap.MonitorDevice) && !monitor.DeviceName.Equals(cap.MonitorDevice, StringComparison.OrdinalIgnoreCase))
            notice("Der gewählte Monitor ist nicht angeschlossen – es wird der Hauptbildschirm aufgenommen.");

        // ---- 2. GPU device on the adapter that drives the monitor
        var adapter = D3DContext.FindAdapterForMonitor(monitor.Handle);
        var d3d = D3DContext.Create(adapter);
        IFrameSource? source = null;
        VideoEncoder? encoder = null;
        FrameConverter? converter = null;
        try
        {
            // ---- 3. capture source
            string backend;
            int srcW, srcH;
            string sourceName;
            int refresh = monitor.RefreshRate % 10 == 9 ? monitor.RefreshRate + 1 : monitor.RefreshRate; // 59.94 Hz → 60
            int fps = Math.Clamp(Math.Min(cap.Fps, Math.Max(30, refresh)), 15, 240);
            if (fps < cap.Fps) Log.Info("Engine", $"Frame rate limited to {fps} FPS by the monitor refresh rate ({monitor.RefreshRate} Hz).");
            if (window != null)
            {
                var target = new CaptureTarget(CaptureTargetKind.Window, window.Handle, window.Title, monitor.RefreshRate);
                var wgc = new WgcCaptureSource(d3d, target, cap.CaptureCursor, fps);
                source = new WgcFrameSource(wgc);
                backend = "Windows Graphics Capture (Fenster)";
                srcW = wgc.Width; srcH = wgc.Height;
                sourceName = $"{window.Title} ({window.ProcessName})";
            }
            else
            {
                var target = new CaptureTarget(CaptureTargetKind.Monitor, monitor.Handle, monitor.DisplayLabel, monitor.RefreshRate);
                source = null;
                backend = "";
                srcW = monitor.Width; srcH = monitor.Height;
                if (cap.Backend != CaptureBackend.WindowsGraphicsCapture)
                {
                    try
                    {
                        var dup = new DuplicationCaptureSource(d3d, target, cap.CaptureCursor, monitor.Width, monitor.Height);
                        source = dup;
                        backend = "Desktop Duplication";
                        srcW = dup.Width; srcH = dup.Height;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("Engine", $"Desktop Duplication not possible: {ex.Message}");
                        if (cap.Backend == CaptureBackend.DesktopDuplication) notice("Desktop Duplication ist nicht verfügbar – verwende Windows Graphics Capture.");
                    }
                }
                if (source == null)
                {
                    var wgc = new WgcCaptureSource(d3d, target, cap.CaptureCursor, fps);
                    source = new WgcFrameSource(wgc);
                    backend = "Windows Graphics Capture";
                    srcW = wgc.Width; srcH = wgc.Height;
                }
                sourceName = monitor.DisplayLabel;
            }

            // ---- 4. output format
            var (outW, outH) = EncoderCatalog.OutputSize(srcW, srcH, cap.TargetHeight, cap.Codec);
            long bitrate = cap.BitrateMode == BitrateMode.Custom
                ? cap.CustomBitrateMbps * 1_000_000L
                : EncoderCatalog.RecommendedBitrate(outW, outH, fps, cap.Codec, cap.Quality);

            // ---- 5. encoder with fallback chain
            var candidates = EncoderCatalog.CandidateOrder(cap.Encoder, d3d.Adapter.Vendor, settings.Performance.HardwareEncoding);
            var errors = new List<string>();
            foreach (var def in candidates)
            {
                bool sameGpu = def.Vendor == null || def.Vendor == d3d.Adapter.Vendor;
                var paths = def.SupportsD3D11Input && sameGpu && d3d.HasVideoProcessor ? new[] { true, false } : new[] { false };
                foreach (bool zeroCopy in paths)
                {
                    if (EncoderProbe.IsKnownBroken(def.Kind, cap.Codec, zeroCopy))
                    {
                        errors.Add($"{def.ShortName}{(zeroCopy ? " (Zero-Copy)" : "")}: Selbsttest fehlgeschlagen");
                        continue;
                    }
                    try
                    {
                        encoder = VideoEncoder.Open(new VideoEncoderSettings(def, cap.Codec, outW, outH, fps, bitrate, cap.Quality, zeroCopy), d3d);
                        break;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{def.ShortName}{(zeroCopy ? " (Zero-Copy)" : "")}: {ex.Message.Split('\n')[0]}");
                    }
                }
                if (encoder != null) break;
            }
            if (encoder == null) throw new InvalidOperationException("Kein Video-Encoder verfügbar:\n" + string.Join("\n", errors));
            if (cap.Encoder != EncoderKind.Auto && encoder.Settings.Encoder.Kind != cap.Encoder)
                notice($"{EncoderCatalog.Get(cap.Encoder).ShortName} ist nicht verfügbar – verwende {encoder.Settings.Encoder.ShortName}.");
            if (!encoder.Settings.Encoder.IsHardware && settings.Performance.HardwareEncoding)
                notice("Kein Hardware-Encoder verfügbar – Software-Encoding belastet die CPU stark.");

            converter = new FrameConverter(d3d, outW, outH, fps);
            var timeline = new Timeline();

            // ---- 6. audio
            AudioPipeline? audio = null;
            try
            {
                audio = new AudioPipeline(settings.Audio, timeline, buffer, firstStreamIndex: 1);
                if (!audio.HasTracks) { audio.Dispose(); audio = null; }
            }
            catch (Exception ex)
            {
                Log.Error("Engine", "Audio could not be initialized", ex);
                notice("Audio konnte nicht gestartet werden – es wird ohne Ton aufgenommen.");
                audio?.Dispose();
                audio = null;
            }

            var streams = new List<StreamFormat> { encoder.Format };
            if (audio != null) streams.AddRange(audio.Formats);
            buffer.Reset(streams);
            buffer.SetRetention(TimeSpan.FromSeconds(settings.Capture.ClipLengthSeconds));
            buffer.SetMaxBytes(settings.Performance.MaxBufferMemoryMb * 1024L * 1024L);

            var pipeline = new VideoPipeline(d3d, source, converter, encoder, buffer, timeline, fps);
            var session = new CaptureSession
            {
                D3D = d3d, Source = source, Converter = converter, Encoder = encoder, Pipeline = pipeline, Audio = audio,
                Timeline = timeline, BackendName = backend, SourceName = sourceName,
                WindowHandle = window?.Handle ?? IntPtr.Zero, WaitingForWindowProcess = waitingFor,
            };
            if (source is WgcFrameSource w) w.Capture.Closed += () => session.SourceClosed = true;
            Log.Info("Engine", $"Session: {sourceName} via {backend} → {encoder.Settings}, audio tracks: {audio?.Formats.Count ?? 0}");
            return session;
        }
        catch
        {
            encoder?.Dispose();
            if (converter != null) lock (d3d.Lock) converter.Dispose();
            source?.Dispose();
            d3d.Dispose();
            throw;
        }
    }
}
