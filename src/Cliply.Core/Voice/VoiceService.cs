using Cliply.Core.Diagnostics;
using Cliply.Core.Engine;
using Cliply.Core.Settings;

namespace Cliply.Core.Voice;

/// <summary>One result of the recognition test (only the command and how certain – never other speech).</summary>
public sealed record VoiceTestResult(DateTime Time, VoiceMatch Match, bool Accepted);

public sealed record VoiceStatus(
    bool Enabled, bool Listening, string? DeviceName, string? Error,
    IReadOnlyList<VoicePhraseInfo> Phrases, VoiceMatch? LastMatch, DateTime? LastMatchTime, float Level,
    bool Testing, IReadOnlyList<VoiceTestResult> TestResults);

/// <summary>
/// Runs the voice-command listener whenever voice commands are enabled and recording is active (or a
/// recognition test runs), rebuilds it when phrases/microphone/sensitivity change and frees the speech models
/// when off.
/// </summary>
public sealed class VoiceService : IDisposable
{
    public const int TestSeconds = 60;

    private readonly SettingsStore _settings;
    private readonly RecordingEngine _engine;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private VoiceCommandListener? _listener;
    private string? _activeKey;
    private VoiceMatch? _lastMatch;
    private DateTime? _lastMatchTime;
    private string? _error;
    private bool _disposed;
    private DateTime _testUntil = DateTime.MinValue;
    private readonly List<VoiceTestResult> _testResults = [];

    /// <summary>A command was recognized (worker thread).</summary>
    public event Action<VoiceMatch>? Recognized;
    /// <summary>Status changed (listening started/stopped, something heard …).</summary>
    public event Action? StatusChanged;

    public VoiceService(SettingsStore settings, RecordingEngine engine)
    {
        _settings = settings;
        _engine = engine;
        _settings.Changed += (_, e) =>
        {
            if (Key(e.Old) != Key(e.New) || e.Old.Voice.Enabled != e.New.Voice.Enabled) Refresh();
        };
        _engine.StateChanged += _ => Refresh();
    }

    private static string Key(AppSettings s)
    {
        var v = s.Voice;
        string device = v.DeviceId.Length > 0 ? v.DeviceId : s.Audio.MicDeviceId;
        return $"{string.Join("\u001f", v.Phrases)}|{device}|{v.Sensitivity}|{v.CooldownSeconds}";
    }

    public bool IsEnabled => _settings.Current.Voice.Enabled;

    public void SetEnabled(bool enabled) => _settings.Update(s => s.Voice.Enabled = enabled);

    public void Toggle() => SetEnabled(!IsEnabled);

    public VoiceStatus GetStatus()
    {
        var l = _listener;
        List<VoiceTestResult> results;
        lock (_testResults) results = [.. _testResults];
        return new VoiceStatus(IsEnabled, l?.IsListening ?? false, l?.DeviceName, l?.Error ?? _error,
            l?.Phrases ?? [], _lastMatch, _lastMatchTime, l?.Level ?? 0, IsTesting, results);
    }

    /// <summary>A recognition test is running: commands are only reported, no clips are saved.</summary>
    public bool IsTesting => DateTime.UtcNow < _testUntil;

    /// <summary>
    /// Starts a recognition test: listens for the commands (also when voice commands are switched off or the
    /// recording is paused) and lists what was recognized and how certain, without saving clips.
    /// Ends by itself after <see cref="TestSeconds"/> seconds.
    /// </summary>
    public void StartTest()
    {
        lock (_testResults) _testResults.Clear();
        var until = DateTime.UtcNow.AddSeconds(TestSeconds);
        _testUntil = until;
        Refresh();
        _ = Task.Delay(TimeSpan.FromSeconds(TestSeconds + 0.5)).ContinueWith(_ =>
        {
            if (_testUntil == until) StopTest();
        });
    }

    public void StopTest()
    {
        _testUntil = DateTime.MinValue;
        Refresh();
    }

    private void AddTestResult(VoiceMatch match, bool accepted)
    {
        lock (_testResults)
        {
            _testResults.Insert(0, new VoiceTestResult(DateTime.Now, match, accepted));
            if (_testResults.Count > 6) _testResults.RemoveAt(_testResults.Count - 1);
        }
        StatusChanged?.Invoke();
    }

    /// <summary>Checks which phrases can be recognized (loads models on demand).</summary>
    public Task<IReadOnlyList<VoicePhraseInfo>> AnalyzeAsync(IEnumerable<string> phrases)
    {
        var list = phrases.ToList();
        return Task.Run(async () =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var r = (IReadOnlyList<VoicePhraseInfo>)SpeechModels.Analyze(list).Select(a => a.Info).ToList();
                // keep only the models the running listener needs
                SpeechModels.ReleaseExcept(_listener?.Phrases.Where(p => p.Supported).Select(p => p.Language!) ?? []);
                return r;
            }
            finally { _gate.Release(); }
        });
    }

    /// <summary>Starts, rebuilds or stops the listener according to settings and recording state.</summary>
    public void Refresh()
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var s = _settings.Current;
                bool shouldRun = s.Voice.Phrases.Count > 0 && !_disposed && ((s.Voice.Enabled && _engine.IsRecording) || IsTesting);
                string key = Key(s);
                if (shouldRun && _listener != null && key == _activeKey) return;

                if (_listener != null)
                {
                    _listener.Dispose();
                    _listener = null;
                    _activeKey = null;
                }
                if (!shouldRun)
                {
                    SpeechModels.ReleaseExcept([]);
                    _error = null;
                    return;
                }

                try
                {
                    var listener = new VoiceCommandListener(s.Voice);
                    listener.Recognized += m =>
                    {
                        if (IsTesting) { AddTestResult(m, accepted: true); return; } // test: no clip
                        _lastMatch = m;
                        _lastMatchTime = DateTime.Now;
                        Recognized?.Invoke(m);
                        StatusChanged?.Invoke();
                    };
                    listener.Rejected += m => { if (IsTesting) AddTestResult(m, accepted: false); };
                    string device = s.Voice.DeviceId.Length > 0 ? s.Voice.DeviceId : s.Audio.MicDeviceId;
                    listener.Start(device);
                    _listener = listener;
                    _activeKey = key;
                    _error = listener.HasActivePhrases ? null : "Keiner der Befehle kann erkannt werden.";
                    SpeechModels.ReleaseExcept(listener.Phrases.Where(p => p.Supported).Select(p => p.Language!));
                }
                catch (Exception ex)
                {
                    _error = ex.Message;
                    Log.Error("Voice", "Voice commands could not be started", ex);
                }
            }
            finally
            {
                _gate.Release();
                StatusChanged?.Invoke();
            }
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _gate.Wait(3000);
        try
        {
            _listener?.Dispose();
            _listener = null;
            SpeechModels.ReleaseExcept([]);
        }
        finally { _gate.Release(); }
    }
}
