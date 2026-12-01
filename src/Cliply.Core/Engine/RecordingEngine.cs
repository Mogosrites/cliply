using System.Diagnostics;
using Cliply.Core.Capture;
using Cliply.Core.Clips;
using Cliply.Core.Diagnostics;
using Cliply.Core.Media;
using Cliply.Core.Replay;
using Cliply.Core.Settings;

namespace Cliply.Core.Engine;

public enum EngineState { Stopped, Starting, Recording, Paused, Error }

public sealed record ClipSavedInfo(
    string Path, string Game, double DurationSeconds, long Bytes, int Width, int Height, int Fps, string Codec, DateTime Created);

public sealed record EngineStatus(
    EngineState State, string? Error, string? Notice,
    double BufferedSeconds, int ClipLengthSeconds, long BufferBytes, long BufferAllocated,
    int Width, int Height, int Fps, string Encoder, bool HardwareEncoder, bool ZeroCopy, string Codec, long BitrateBps,
    string Backend, string Source, long FramesEncoded, long FramesSkipped, double EncodeMs,
    int AudioTracks, string? SystemAudioDevice, string? MicDevice, float SystemPeak, float MicPeak,
    DateTime? RecordingSince, int ClipsSavedThisSession);

/// <summary>
/// Orchestrates recording: builds/tears down capture sessions, keeps the replay buffer,
/// saves clips without interrupting capture, applies settings and self-heals via a watchdog
/// (lost GPU device, disconnected monitor, encoder failures …).
/// </summary>
public sealed class RecordingEngine : IDisposable
{
    private readonly SettingsStore _settings;
    private readonly ReplayBuffer _buffer = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly Timer _watchdog;
    private CaptureSession? _session;
    private volatile EngineState _state = EngineState.Stopped;
    private string? _error;
    private string? _notice;
    private DateTime? _since;
    private int _restartFailures;
    private long _nextAutoStartTicks;
    private int _restarting;
    private int _clipsSaved;
    private volatile bool _wantRunning;
    private bool _disposed;

    public event Action<EngineState>? StateChanged;
    public event Action<ClipSavedInfo>? ClipSaved;
    public event Action<string>? ClipSaveFailed;
    /// <summary>User-relevant hints (encoder fallback, missing monitor …).</summary>
    public event Action<string>? Notice;

    public RecordingEngine(SettingsStore settings)
    {
        _settings = settings;
        _settings.Changed += OnSettingsChanged;
        _watchdog = new Timer(_ => Watchdog(), null, 2000, 2000);
    }

    public EngineState State => _state;
    /// <summary>Encoder settings of the running session (null when stopped).</summary>
    public VideoEncoderSettings? CurrentEncoder => _session?.Encoder.Settings;
    public bool IsRecording => _state is EngineState.Recording or EngineState.Paused;
    public ReplayBuffer Buffer => _buffer;

    private void SetState(EngineState state)
    {
        if (_state == state) return;
        _state = state;
        Log.Info("Engine", $"State: {state}");
        try { StateChanged?.Invoke(state); } catch (Exception ex) { Log.Error("Engine", "StateChanged handler failed", ex); }
    }

    private void RaiseNotice(string message)
    {
        _notice = message;
        Log.Warn("Engine", message);
        try { Notice?.Invoke(message); } catch { }
    }

    // ------------------------------------------------------------------ lifecycle

    public async Task StartAsync()
    {
        _wantRunning = true;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StartCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task StartCoreAsync()
    {
        if (_session != null || _disposed) return;
        SetState(EngineState.Starting);
        _notice = null;
        var settings = _settings.Current;
        try
        {
            if (settings.Performance.HighPriority)
            {
                try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
            }
            await WgcCaptureSource.RequestBorderlessAccessAsync().ConfigureAwait(false);
            var session = await Task.Run(() => CaptureSessionFactory.Create(settings, _buffer, RaiseNotice)).ConfigureAwait(false);
            session.Start();
            _session = session;
            _error = null;
            _since = DateTime.Now;
            SetState(EngineState.Recording);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            Log.Error("Engine", "Recording could not be started", ex);
            _restartFailures++;
            _nextAutoStartTicks = Environment.TickCount64 + Math.Min(60_000, 2_000 * (1 << Math.Min(5, _restartFailures)));
            SetState(EngineState.Error);
        }
    }

    public async Task StopAsync()
    {
        _wantRunning = false;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            StopCore();
            _error = null;
            SetState(EngineState.Stopped);
        }
        finally { _lifecycle.Release(); }
    }

    private void StopCore()
    {
        var s = Interlocked.Exchange(ref _session, null);
        if (s == null) return;
        s.Dispose();
        _buffer.Clear();
        _since = null;
    }

    public async Task RestartAsync(string reason)
    {
        if (Interlocked.Exchange(ref _restarting, 1) == 1) return;
        try
        {
            Log.Info("Engine", $"Restarting recording: {reason}");
            await _lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                StopCore();
                if (_wantRunning) await StartCoreAsync().ConfigureAwait(false);
            }
            finally { _lifecycle.Release(); }
        }
        finally { Interlocked.Exchange(ref _restarting, 0); }
    }

    public Task ToggleRecordingAsync() => IsRecording || _state == EngineState.Starting ? StopAsync() : StartAsync();

    /// <summary>
    /// Pauses recording and discards the buffer: nothing from before the pause stays in memory or can end up in
    /// a later clip (it would otherwise be older than the clip length by the time recording resumes).
    /// </summary>
    public void Pause()
    {
        var s = _session;
        if (s == null || _state != EngineState.Recording) return;
        s.Timeline.Pause();
        _buffer.Clear();
        SetState(EngineState.Paused);
    }

    public void Resume()
    {
        var s = _session;
        if (s == null || _state != EngineState.Paused) return;
        _buffer.Clear(); // packets that were still being encoded when the pause began
        s.Timeline.Resume();
        SetState(EngineState.Recording);
    }

    public void TogglePause()
    {
        if (_state == EngineState.Paused) Resume();
        else Pause();
    }

    public void SetClipLength(int seconds) => _settings.Update(s => s.Capture.ClipLengthSeconds = seconds);

    public int CycleClipLength()
    {
        int next = SettingsOptions.NextClipLength(_settings.Current.Capture.ClipLengthSeconds);
        SetClipLength(next);
        return next;
    }

    // ------------------------------------------------------------------ settings

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Old.Capture.ClipLengthSeconds != e.New.Capture.ClipLengthSeconds)
            _buffer.SetRetention(TimeSpan.FromSeconds(e.New.Capture.ClipLengthSeconds));
        if (e.Old.Performance.MaxBufferMemoryMb != e.New.Performance.MaxBufferMemoryMb)
            _buffer.SetMaxBytes(e.New.Performance.MaxBufferMemoryMb * 1024L * 1024L);
        if (e.Old.Audio.SystemVolume != e.New.Audio.SystemVolume || e.Old.Audio.MicVolume != e.New.Audio.MicVolume)
            _session?.Audio?.SetVolumes(e.New.Audio.SystemVolume, e.New.Audio.MicVolume);

        if (NeedsRestart(e.Old, e.New) && (_session != null || _state == EngineState.Error))
            _ = RestartAsync("settings changed");
    }

    private static bool NeedsRestart(AppSettings a, AppSettings b)
    {
        var ca = a.Capture; var cb = b.Capture;
        bool capture = ca.Mode != cb.Mode || ca.MonitorDevice != cb.MonitorDevice || ca.WindowProcess != cb.WindowProcess ||
                       ca.Backend != cb.Backend || ca.CaptureCursor != cb.CaptureCursor || ca.Resolution != cb.Resolution ||
                       ca.Fps != cb.Fps || ca.Encoder != cb.Encoder || ca.Codec != cb.Codec || ca.Quality != cb.Quality ||
                       ca.BitrateMode != cb.BitrateMode || (cb.BitrateMode == BitrateMode.Custom && ca.CustomBitrateMbps != cb.CustomBitrateMbps);
        var aa = a.Audio; var ab = b.Audio;
        bool audio = aa.SystemEnabled != ab.SystemEnabled || aa.MicEnabled != ab.MicEnabled || aa.SystemDeviceId != ab.SystemDeviceId ||
                     aa.MicDeviceId != ab.MicDeviceId || aa.SeparateTracks != ab.SeparateTracks;
        return capture || audio || a.Performance.HardwareEncoding != b.Performance.HardwareEncoding;
    }

    // ------------------------------------------------------------------ watchdog

    private void Watchdog()
    {
        if (_disposed) return;
        try
        {
            GameDetector.TrackForeground();
            var s = _session;
            if (s == null)
            {
                if (_wantRunning && _state == EngineState.Error && Environment.TickCount64 >= _nextAutoStartTicks && _restarting == 0)
                    _ = RestartAsync("automatic retry after error");
                return;
            }
            if (_state != EngineState.Recording) return;

            string? problem = null;
            if (s.Pipeline.Fault != null) problem = $"Video-Encoder-Fehler: {s.Pipeline.Fault.Message}";
            else if (Environment.TickCount64 - s.Pipeline.LastHeartbeatTicks > 6000) problem = "Aufnahme-Thread reagiert nicht";
            else if (s.D3D.DeviceRemovedReason != 0) problem = $"Grafikkarte zurückgesetzt (0x{s.D3D.DeviceRemovedReason:X8})";
            else if (s.SourceClosed) problem = "Aufnahmequelle wurde geschlossen";
            else if (s.WaitingForWindowProcess != null &&
                     DisplayEnumerator.GetCapturableWindows().Any(w => w.ProcessName.Equals(s.WaitingForWindowProcess, StringComparison.OrdinalIgnoreCase)))
                problem = "Zielfenster ist jetzt verfügbar";

            if (problem != null)
            {
                RaiseNotice($"Aufnahme wird neu gestartet: {problem}");
                _ = RestartAsync(problem);
            }
            else if (_restartFailures > 0 && _since.HasValue && DateTime.Now - _since.Value > TimeSpan.FromMinutes(1))
            {
                _restartFailures = 0;
            }
        }
        catch (Exception ex) { Log.Error("Engine", "Watchdog failed", ex); }
    }

    // ------------------------------------------------------------------ clips

    /// <summary>Saves the last N seconds (default: configured clip length). Capture keeps running.</summary>
    public async Task<ClipSavedInfo?> SaveClipAsync(int? seconds = null)
    {
        var session = _session;
        if (session == null)
        {
            ClipSaveFailed?.Invoke("Die Aufnahme ist nicht aktiv – es gibt nichts zu speichern.");
            return null;
        }
        var settings = _settings.Current;
        int length = seconds ?? settings.Capture.ClipLengthSeconds;
        long endUs = session.Timeline.NowUs;
        var created = DateTime.Now;
        string game = GameDetector.Detect(session.WindowHandle);
        var sw = Stopwatch.StartNew();
        if (!session.Timeline.IsPaused) await Task.Delay(350).ConfigureAwait(false); // let encoder + audio catch up

        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            using var snapshot = _buffer.CreateSnapshot(endUs, length * 1_000_000L)
                ?? throw new InvalidOperationException("Der Replay-Buffer ist noch leer.");
            string ext = settings.Storage.Container == ClipContainer.Mkv ? ".mkv" : ".mp4";
            string path = ClipNaming.CreatePath(settings.Storage.ClipsFolder, game, created, ext);
            var result = await Task.Run(() => ClipMuxer.Write(snapshot, path, settings.Storage.Container,
                new ClipMetadata(game, game, created.ToUniversalTime()))).ConfigureAwait(false);
            var video = snapshot.Streams[0];
            var info = new ClipSavedInfo(path, game, result.DurationSeconds, result.Bytes, video.Width, video.Height,
                video.FrameRate.num / Math.Max(1, video.FrameRate.den), video.CodecId.ToString().Replace("AV_CODEC_ID_", ""), created);
            Interlocked.Increment(ref _clipsSaved);
            Log.Info("Clips", $"Saved {Path.GetFileName(path)} ({result.DurationSeconds:F1} s, {result.Bytes / 1024 / 1024.0:F1} MB) in {sw.ElapsedMilliseconds} ms");
            try { ClipSaved?.Invoke(info); } catch (Exception ex) { Log.Error("Engine", "ClipSaved handler failed", ex); }
            return info;
        }
        catch (Exception ex)
        {
            Log.Error("Clips", "Saving the clip failed", ex);
            ClipSaveFailed?.Invoke(ex.Message);
            return null;
        }
        finally { _saveLock.Release(); }
    }

    // ------------------------------------------------------------------ status

    public EngineStatus GetStatus()
    {
        var s = _session;
        var st = _buffer.GetStats();
        var settings = _settings.Current;
        var enc = s?.Encoder.Settings;
        return new EngineStatus(
            _state, _error, _notice,
            st.BufferedDurationUs / 1_000_000.0, settings.Capture.ClipLengthSeconds, st.Bytes, st.AllocatedBytes,
            s?.Width ?? 0, s?.Height ?? 0, s?.Fps ?? 0,
            enc?.Encoder.ShortName ?? "–", enc?.Encoder.IsHardware ?? false, enc?.UseD3D11 ?? false,
            enc == null ? "–" : enc.Codec == VideoCodec.H264 ? "H.264" : "H.265", enc?.Bitrate ?? 0,
            s?.BackendName ?? "–", s?.SourceName ?? "–",
            s?.Pipeline.FramesEncoded ?? 0, s?.Pipeline.FramesSkipped ?? 0, s?.Pipeline.AverageEncodeMs ?? 0,
            s?.Audio?.Formats.Count ?? 0,
            s?.Audio?.SystemSource?.DeviceName, s?.Audio?.MicSource?.DeviceName,
            s?.Audio?.SystemSource?.Peak ?? 0, s?.Audio?.MicSource?.Peak ?? 0,
            _since, _clipsSaved);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watchdog.Dispose();
        _settings.Changed -= OnSettingsChanged;
        _lifecycle.Wait(5000);
        try { StopCore(); } finally { _lifecycle.Release(); }
    }
}
