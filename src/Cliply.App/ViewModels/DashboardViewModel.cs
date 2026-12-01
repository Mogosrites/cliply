using System.Collections.ObjectModel;
using Cliply.App.Infrastructure;
using Cliply.Core.Clips;
using Cliply.Core.Diagnostics;
using Cliply.Core.Engine;
using Cliply.Core.Media;
using Cliply.Core.Settings;

namespace Cliply.App.ViewModels;

public sealed class DashboardViewModel : ObservableObject
{
    private EngineStatus? _status;
    private PerfSample _perf;
    private int _tick;

    public DashboardViewModel()
    {
        ClipLengthOptions = SettingsOptions.ClipLengths.Select(s => Strings.Format("Seconds", s)).ToList();
        QualityOptions = ["Performance", "Balanced", "Quality"];
        Update();
        RefreshRecent();
    }

    // ------------------------------------------------------------------ status

    public EngineState State => _status?.State ?? EngineState.Stopped;
    public bool IsActive => State is EngineState.Recording or EngineState.Paused;
    public bool IsRecording => State == EngineState.Recording;

    public string StateText => Strings.Get(State switch
    {
        EngineState.Recording => "State.Recording", EngineState.Paused => "State.Paused",
        EngineState.Starting => "State.Starting", EngineState.Error => "State.Error", _ => "State.Stopped",
    });

    public string StateDescription => State switch
    {
        EngineState.Recording => Strings.Format("Dash.BufferRecording", ClipLength),
        EngineState.Paused => Strings.Get("Dash.BufferPaused"),
        EngineState.Error => _status?.Error ?? "",
        _ => Strings.Get("Dash.BufferStopped"),
    };

    public string StateBrushKey => State switch
    {
        EngineState.Recording or EngineState.Error => "CliplyRecordingBrush",
        EngineState.Paused or EngineState.Starting => "CliplyPausedBrush",
        _ => "CliplyStoppedBrush",
    };

    public double BufferPercent => _status == null || ClipLength == 0 ? 0 : Math.Clamp(_status.BufferedSeconds / ClipLength * 100, 0, 100);

    public string BufferText => _status == null || !IsActive ? "–"
        : $"{Math.Min(_status.BufferedSeconds, ClipLength):0.0} / {ClipLength} s  ·  {Fmt.Bytes(_status.BufferBytes)} RAM";

    public string PauseText => Strings.Get(State == EngineState.Paused ? "Dash.Resume" : "Dash.Pause");
    public string PauseGlyph => State == EngineState.Paused ? "" : "";
    public string StartStopText => Strings.Get(IsActive ? "Dash.Stop" : "Dash.Start");
    public string StartStopGlyph => IsActive ? "" : "";
    public string SaveHotkeyText => AppHost.SaveHotkeyText;

    /// <summary>First start after installation: short explanation of how Cliply works.</summary>
    public bool ShowWelcome => AppHost.Settings.Current.General.ShowWelcome;
    public string WelcomeText => Strings.Format("Dash.WelcomeText", ClipLength, AppHost.SaveHotkeyText, AppHost.Settings.Current.Storage.ClipsFolder);
    public void DismissWelcome()
    {
        if (ShowWelcome) AppHost.Settings.Update(s => s.General.ShowWelcome = false);
    }
    public string SourceText => _status == null || !IsActive ? "" : $"{Strings.Get("Dash.Source")}: {_status.Source} · {_status.Backend}";

    // ------------------------------------------------------------------ clip length & quality (quick settings)

    public int ClipLength => AppHost.Settings.Current.Capture.ClipLengthSeconds;
    public List<string> ClipLengthOptions { get; }

    public int ClipLengthIndex
    {
        get => Array.IndexOf(SettingsOptions.ClipLengths, ClipLength);
        set
        {
            if (value < 0 || value >= SettingsOptions.ClipLengths.Length || SettingsOptions.ClipLengths[value] == ClipLength) return;
            AppHost.Engine.SetClipLength(SettingsOptions.ClipLengths[value]);
            Raise(); Raise(nameof(StateDescription)); Raise(nameof(BufferText)); Raise(nameof(BufferPercent));
        }
    }

    public List<string> QualityOptions { get; }

    public int QualityIndex
    {
        get => (int)AppHost.Settings.Current.Capture.Quality;
        set
        {
            if (value < 0 || value == QualityIndex) return;
            AppHost.Settings.Update(s => s.Capture.Quality = (QualityPreset)value);
            Raise();
        }
    }

    // ------------------------------------------------------------------ video / encoder / storage cards

    public string VideoValue => _status is { Width: > 0 } s ? $"{s.Width} × {s.Height}" : "–";
    public string VideoDetails => _status is { Width: > 0 } s ? $"{s.Fps} FPS · {s.Codec} · {s.BitrateBps / 1_000_000} {Strings.Get("Unit.Mbps")}" : "";
    public string EncoderValue => _status?.Encoder is { } e && e != "–" ? e : "–";
    public string EncoderBadge => _status == null || _status.Width == 0 ? "" :
        Strings.Get(_status.HardwareEncoder ? "Dash.Hardware" : "Dash.Software") + (_status.ZeroCopy ? " · " + Strings.Get("Dash.ZeroCopy") : "");
    public bool EncoderIsSoftware => _status is { Width: > 0, HardwareEncoder: false };

    public string StorageValue => Fmt.Bytes(AppHost.Library.TotalBytes);
    public string StorageDetails
    {
        get
        {
            var st = AppHost.Settings.Current.Storage;
            var (free, _) = StorageManager.DriveSpace(st.ClipsFolder);
            string clips = Strings.Format("Dash.Clips", Fmt.Count(AppHost.Library.Clips.Count));
            return free > 0 ? $"{clips} · {Strings.Format("Dash.FreeSpace", Fmt.Bytes(free))}" : clips;
        }
    }
    public double StoragePercent => Math.Clamp(AppHost.Library.TotalBytes / (AppHost.Settings.Current.Storage.MaxStorageGb * 1024 * 1024 * 1024) * 100, 0, 100);
    public string StorageLimitText => $"Limit {AppHost.Settings.Current.Storage.MaxStorageGb:0} GB";

    // ------------------------------------------------------------------ performance

    public double CpuPercent => _perf.ProcessCpu;
    public string CpuText => Fmt.Percent(_perf.ProcessCpu);
    public string CpuSystemText => $"System {Fmt.Percent(_perf.SystemCpu)}";
    public double RamValue => Math.Min(100, _perf.ProcessMemoryMb / 20);
    public string RamText => Fmt.Bytes(_perf.ProcessMemoryMb * 1024 * 1024);
    public double GpuPercent => _perf.ProcessGpu;
    public string GpuText => Fmt.Percent(_perf.ProcessGpu);
    public string GpuSystemText => $"System {Fmt.Percent(_perf.SystemGpu)}";
    public string EncodeText => _status is { Width: > 0 } s ? $"{s.EncodeMs:0.0} ms" : "–";
    public string DroppedText => _status is { Width: > 0 } s ? $"{s.FramesSkipped:N0} / {s.FramesEncoded:N0}" : "–";

    // ------------------------------------------------------------------ audio

    public bool SystemAudioEnabled
    {
        get => AppHost.Settings.Current.Audio.SystemEnabled;
        set { if (value != SystemAudioEnabled) { AppHost.Settings.Update(s => s.Audio.SystemEnabled = value); Raise(); } }
    }

    public bool MicEnabled
    {
        get => AppHost.Settings.Current.Audio.MicEnabled;
        set { if (value != MicEnabled) { AppHost.Settings.Update(s => s.Audio.MicEnabled = value); Raise(); } }
    }

    public string SystemDeviceText => SystemAudioEnabled ? _status?.SystemAudioDevice ?? "…" : Strings.Get("Dash.Off");
    public string MicDeviceText => MicEnabled ? _status?.MicDevice ?? "…" : Strings.Get("Dash.Off");
    public double SystemLevel => LevelToPercent(_status?.SystemPeak ?? 0);
    public double MicLevel => LevelToPercent(_status?.MicPeak ?? 0);

    public bool VoiceEnabled
    {
        get => AppHost.Voice.IsEnabled;
        set { if (value != VoiceEnabled) { AppHost.Voice.SetEnabled(value); Raise(); Raise(nameof(VoiceText)); } }
    }

    public string VoiceText
    {
        get
        {
            var st = AppHost.Voice.GetStatus();
            if (!st.Enabled) return Strings.Get("Dash.Off");
            if (st.Error != null) return st.Error;
            string phrases = string.Join(", ", AppHost.Settings.Current.Voice.Phrases.Take(3).Select(p => $"„{p}“"));
            return st.Listening ? phrases : Strings.Get(AppHost.Engine.IsRecording ? "Voice.StatusStarting" : "Voice.StatusWaiting");
        }
    }

    private static double LevelToPercent(float peak)
    {
        if (peak <= 0.0001f) return 0;
        double db = 20 * Math.Log10(peak);
        return Math.Clamp((db + 60) / 60 * 100, 0, 100);
    }

    // ------------------------------------------------------------------ recent clips

    public ObservableCollection<ClipItem> RecentClips { get; } = [];
    public bool HasRecentClips => RecentClips.Count > 0;
    public string NoClipsText => Strings.Format("Dash.NoClips", AppHost.SaveHotkeyText);

    public void RefreshRecent()
    {
        var latest = AppHost.Library.Clips.Take(4).ToList();
        if (latest.Select(c => c.Path).SequenceEqual(RecentClips.Select(c => c.Entry.Path))) return;
        RecentClips.Clear();
        foreach (var c in latest) RecentClips.Add(new ClipItem(c));
        Raise(nameof(HasRecentClips));
        Raise(nameof(StorageValue)); Raise(nameof(StorageDetails)); Raise(nameof(StoragePercent));
    }

    /// <summary>Called by the page timer (every 500 ms while visible).</summary>
    public void Update()
    {
        _status = AppHost.Engine.GetStatus();
        if (_tick++ % 2 == 0) _perf = AppHost.Perf.Sample();
        RaiseAll();
    }
}
