using System.Reflection;
using System.Text;
using Cliply.App.Infrastructure;
using Cliply.Core.Audio;
using Cliply.Core.Capture;
using Cliply.Core.Clips;
using Cliply.Core.Diagnostics;
using Cliply.Core.Hotkeys;
using Cliply.Core.Media;
using Cliply.Core.Settings;

namespace Cliply.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private static SettingsStore Store => AppHost.Settings;
    private static AppSettings S => Store.Current;

    private IReadOnlyList<MonitorInfo> _monitors = [];
    private IReadOnlyList<WindowInfo> _windows = [];
    private IReadOnlyList<AudioDeviceInfo> _outputs = [];
    private IReadOnlyList<AudioDeviceInfo> _inputs = [];
    private string _probeText = "";
    private bool _probing;
    private PerfSample _perf;

    public SettingsViewModel()
    {
        Reload();
    }

    public void Reload()
    {
        _monitors = DisplayEnumerator.GetMonitors();
        _windows = DisplayEnumerator.GetCapturableWindows();
        _outputs = AudioDevices.GetOutputDevices();
        _inputs = AudioDevices.GetInputDevices();
        RaiseAll();
    }

    private void Update(Action<AppSettings> change, string? property = null)
    {
        Store.Update(change);
        if (property != null) Raise(property);
    }

    // ------------------------------------------------------------------ general

    public bool Autostart { get => S.General.Autostart; set => Update(s => s.General.Autostart = value, nameof(Autostart)); }
    public bool StartInBackground { get => S.General.StartInBackground; set => Update(s => s.General.StartInBackground = value); }
    public bool MinimizeToTray { get => S.General.MinimizeToTrayOnClose; set => Update(s => s.General.MinimizeToTrayOnClose = value); }
    public bool RecordOnStartup { get => S.General.RecordOnStartup; set => Update(s => s.General.RecordOnStartup = value); }
    public bool PlaySaveSound { get => S.General.PlaySaveSound; set => Update(s => s.General.PlaySaveSound = value); }
    public bool ShowSaveNotification { get => S.General.ShowSaveNotification; set => Update(s => s.General.ShowSaveNotification = value); }

    public List<string> LanguageOptions { get; } = ["Deutsch", "English"];
    public int LanguageIndex
    {
        get => S.General.Language == "en" ? 1 : 0;
        set { if (value >= 0 && value != LanguageIndex) { Update(s => s.General.Language = value == 1 ? "en" : "de"); Raise(nameof(LanguageRestartVisible)); } }
    }
    public bool LanguageRestartVisible => (S.General.Language == "en") != !Strings.IsGerman;

    public List<string> ThemeOptions { get; } = [Strings.Get("Set.ThemeDark"), Strings.Get("Set.ThemeLight"), Strings.Get("Set.ThemeSystem")];
    public int ThemeIndex { get => (int)S.General.Theme; set { if (value >= 0) Update(s => s.General.Theme = (ThemeMode)value); } }

    // ------------------------------------------------------------------ capture

    public List<string> CaptureModeOptions { get; } = [Strings.Get("Set.ModeMonitor"), Strings.Get("Set.ModeWindow")];
    public int CaptureModeIndex
    {
        get => (int)S.Capture.Mode;
        set { if (value >= 0 && value != CaptureModeIndex) { Update(s => s.Capture.Mode = (CaptureMode)value); Raise(nameof(IsWindowMode)); Raise(nameof(IsMonitorMode)); } }
    }
    public bool IsWindowMode => S.Capture.Mode == CaptureMode.Window;
    public bool IsMonitorMode => !IsWindowMode;

    public List<string> MonitorOptions => [Strings.Get("Set.PrimaryMonitor"), .. _monitors.Select(m => m.DisplayLabel)];
    public int MonitorIndex
    {
        get
        {
            if (string.IsNullOrEmpty(S.Capture.MonitorDevice)) return 0;
            int i = _monitors.ToList().FindIndex(m => m.DeviceName.Equals(S.Capture.MonitorDevice, StringComparison.OrdinalIgnoreCase));
            return i < 0 ? 0 : i + 1;
        }
        set
        {
            if (value < 0 || value == MonitorIndex) return;
            string device = value == 0 ? "" : _monitors[value - 1].DeviceName;
            Update(s => s.Capture.MonitorDevice = device);
        }
    }

    public List<string> WindowOptions
    {
        get
        {
            var list = _windows.Select(w => w.DisplayLabel).ToList();
            if (!string.IsNullOrEmpty(S.Capture.WindowProcess) && !_windows.Any(w => w.ProcessName.Equals(S.Capture.WindowProcess, StringComparison.OrdinalIgnoreCase)))
                list.Insert(0, $"{S.Capture.WindowTitle} ({S.Capture.WindowProcess})");
            return list;
        }
    }

    public int WindowIndex
    {
        get
        {
            if (string.IsNullOrEmpty(S.Capture.WindowProcess)) return -1;
            bool missing = !_windows.Any(w => w.ProcessName.Equals(S.Capture.WindowProcess, StringComparison.OrdinalIgnoreCase));
            if (missing) return 0;
            return _windows.ToList().FindIndex(w => w.ProcessName.Equals(S.Capture.WindowProcess, StringComparison.OrdinalIgnoreCase) && w.Title == S.Capture.WindowTitle) is int i and >= 0
                ? i : _windows.ToList().FindIndex(w => w.ProcessName.Equals(S.Capture.WindowProcess, StringComparison.OrdinalIgnoreCase));
        }
        set
        {
            var options = WindowOptions;
            if (value < 0 || value >= options.Count) return;
            int offset = options.Count - _windows.Count;
            if (value < offset) return;
            var w = _windows[value - offset];
            Update(s => { s.Capture.WindowProcess = w.ProcessName; s.Capture.WindowTitle = w.Title; });
        }
    }

    public void RefreshWindows()
    {
        _windows = DisplayEnumerator.GetCapturableWindows();
        Raise(nameof(WindowOptions));
        Raise(nameof(WindowIndex));
    }

    public List<string> ResolutionOptions { get; } = ["1920 × 1080 (1080p)", "2560 × 1440 (1440p)", Strings.Get("Set.ResOriginal")];
    public int ResolutionIndex { get => (int)S.Capture.Resolution; set { if (value >= 0) Update(s => s.Capture.Resolution = (ResolutionPreset)value); } }

    public List<string> FpsOptions { get; } = SettingsOptions.FrameRates.Select(f => $"{f} FPS").ToList();
    public int FpsIndex { get => Array.IndexOf(SettingsOptions.FrameRates, S.Capture.Fps); set { if (value >= 0) Update(s => s.Capture.Fps = SettingsOptions.FrameRates[value]); } }

    public List<string> ClipLengthOptions { get; } = SettingsOptions.ClipLengths.Select(c => Strings.Format("Seconds", c)).ToList();
    public int ClipLengthIndex
    {
        get => Array.IndexOf(SettingsOptions.ClipLengths, S.Capture.ClipLengthSeconds);
        set { if (value >= 0) Update(s => s.Capture.ClipLengthSeconds = SettingsOptions.ClipLengths[value], nameof(BufferEstimateText)); }
    }

    public List<string> EncoderOptions
    {
        get
        {
            var list = new List<string> { Strings.Get("Set.EncoderAuto") };
            foreach (var def in EncoderCatalog.All)
            {
                var results = EncoderProbe.Results;
                string suffix = "";
                if (results != null)
                {
                    bool ok = results.Any(r => r.Kind == def.Kind && r.Usable);
                    suffix = ok ? "" : Strings.IsGerman ? "  – nicht verfügbar" : "  – not available";
                }
                list.Add(def.DisplayName + suffix);
            }
            return list;
        }
    }
    public int EncoderIndex { get => (int)S.Capture.Encoder; set { if (value >= 0) Update(s => s.Capture.Encoder = (EncoderKind)value); } }

    public List<string> CodecOptions { get; } = ["H.264 (AVC)", "H.265 (HEVC)"];
    public int CodecIndex { get => (int)S.Capture.Codec; set { if (value >= 0) Update(s => s.Capture.Codec = (VideoCodec)value, nameof(BufferEstimateText)); } }

    public List<string> QualityOptions { get; } = ["Performance", "Balanced", "Quality"];
    public int QualityIndex { get => (int)S.Capture.Quality; set { if (value >= 0) Update(s => s.Capture.Quality = (QualityPreset)value, nameof(BufferEstimateText)); } }

    public List<string> BitrateModeOptions { get; } = [Strings.Get("Set.BitrateAuto"), Strings.Get("Set.BitrateCustom")];
    public int BitrateModeIndex
    {
        get => (int)S.Capture.BitrateMode;
        set { if (value >= 0 && value != BitrateModeIndex) { Update(s => s.Capture.BitrateMode = (BitrateMode)value); Raise(nameof(IsCustomBitrate)); Raise(nameof(BufferEstimateText)); } }
    }
    public bool IsCustomBitrate => S.Capture.BitrateMode == BitrateMode.Custom;
    public double CustomBitrate
    {
        get => S.Capture.CustomBitrateMbps;
        set { if (!double.IsNaN(value) && (int)value != S.Capture.CustomBitrateMbps) Update(s => s.Capture.CustomBitrateMbps = (int)value, nameof(BufferEstimateText)); }
    }

    public bool CaptureCursor { get => S.Capture.CaptureCursor; set => Update(s => s.Capture.CaptureCursor = value); }

    public List<string> BackendOptions { get; } = [Strings.Get("Set.BackendAuto"), "Desktop Duplication", "Windows Graphics Capture"];
    public int BackendIndex { get => (int)S.Capture.Backend; set { if (value >= 0) Update(s => s.Capture.Backend = (CaptureBackend)value); } }

    // ------------------------------------------------------------------ audio

    public bool SystemAudioEnabled { get => S.Audio.SystemEnabled; set => Update(s => s.Audio.SystemEnabled = value); }
    public bool MicEnabled { get => S.Audio.MicEnabled; set => Update(s => s.Audio.MicEnabled = value); }
    public bool SeparateTracks { get => S.Audio.SeparateTracks; set => Update(s => s.Audio.SeparateTracks = value); }
    public double SystemVolume { get => S.Audio.SystemVolume; set { if ((int)value != S.Audio.SystemVolume) Update(s => s.Audio.SystemVolume = (int)value); } }
    public double MicVolume { get => S.Audio.MicVolume; set { if ((int)value != S.Audio.MicVolume) Update(s => s.Audio.MicVolume = (int)value); } }

    public List<string> OutputOptions => [Strings.Get("Set.DefaultDevice"), .. _outputs.Select(d => d.Name)];
    public int OutputIndex
    {
        get { int i = _outputs.ToList().FindIndex(d => d.Id == S.Audio.SystemDeviceId); return i < 0 ? 0 : i + 1; }
        set { if (value >= 0 && value != OutputIndex) Update(s => s.Audio.SystemDeviceId = value == 0 ? "" : _outputs[value - 1].Id); }
    }

    public List<string> InputOptions => [Strings.Get("Set.DefaultDevice"), .. _inputs.Select(d => d.Name)];
    public int InputIndex
    {
        get { int i = _inputs.ToList().FindIndex(d => d.Id == S.Audio.MicDeviceId); return i < 0 ? 0 : i + 1; }
        set { if (value >= 0 && value != InputIndex) Update(s => s.Audio.MicDeviceId = value == 0 ? "" : _inputs[value - 1].Id); }
    }

    // ------------------------------------------------------------------ hotkeys

    public string HotkeySave { get => S.Hotkeys.SaveClip; set => Update(s => s.Hotkeys.SaveClip = value ?? ""); }
    public string HotkeyPause { get => S.Hotkeys.TogglePause; set => Update(s => s.Hotkeys.TogglePause = value ?? ""); }
    public string HotkeyToggle { get => S.Hotkeys.ToggleRecording; set => Update(s => s.Hotkeys.ToggleRecording = value ?? ""); }
    public string HotkeyLength { get => S.Hotkeys.CycleClipLength; set => Update(s => s.Hotkeys.CycleClipLength = value ?? ""); }
    public string HotkeyVoice { get => S.Hotkeys.ToggleVoice; set => Update(s => s.Hotkeys.ToggleVoice = value ?? ""); }

    /// <summary>Returns an error text if another Cliply action already uses the gesture.</summary>
    public string? FindDuplicate(HotkeyAction action, string gesture)
    {
        var h = S.Hotkeys;
        var map = new (HotkeyAction A, string G, string Name)[]
        {
            (HotkeyAction.SaveClip, h.SaveClip, Strings.Get("Set.HotkeySave")),
            (HotkeyAction.TogglePause, h.TogglePause, Strings.Get("Set.HotkeyPause")),
            (HotkeyAction.ToggleRecording, h.ToggleRecording, Strings.Get("Set.HotkeyToggle")),
            (HotkeyAction.CycleClipLength, h.CycleClipLength, Strings.Get("Set.HotkeyLength")),
            (HotkeyAction.ToggleVoice, h.ToggleVoice, Strings.Get("Set.HotkeyVoice")),
        };
        var hit = map.FirstOrDefault(m => m.A != action && !string.IsNullOrEmpty(m.G) &&
                                          HotkeyGesture.Parse(m.G) == HotkeyGesture.Parse(gesture));
        return hit.Name == null ? null : (Strings.IsGerman ? $"Bereits verwendet für „{hit.Name}“." : $"Already used for “{hit.Name}”.");
    }

    // ------------------------------------------------------------------ storage

    public string ClipsFolder => S.Storage.ClipsFolder;
    /// <summary>Folder path, plus a warning when the folder is synced to OneDrive (every clip would be uploaded).</summary>
    public string ClipsFolderText => StorageSettings.IsInOneDrive(S.Storage.ClipsFolder)
        ? S.Storage.ClipsFolder + "\n" + Strings.Get("Set.FolderOneDrive")
        : S.Storage.ClipsFolder;
    public void SetClipsFolder(string folder)
    {
        Update(s => s.Storage.ClipsFolder = folder, nameof(ClipsFolder));
        Raise(nameof(ClipsFolderText));
    }

    public List<string> FormatOptions { get; } = ["MP4", "MKV"];
    public int FormatIndex { get => (int)S.Storage.Container; set { if (value >= 0) Update(s => s.Storage.Container = (ClipContainer)value); } }
    public double MaxStorageGb { get => S.Storage.MaxStorageGb; set { if (!double.IsNaN(value) && Math.Abs(value - S.Storage.MaxStorageGb) > 0.01) Update(s => s.Storage.MaxStorageGb = value, nameof(UsageText)); } }
    public bool AutoDelete { get => S.Storage.AutoDeleteEnabled; set => Update(s => s.Storage.AutoDeleteEnabled = value); }
    public double AutoDeleteDays { get => S.Storage.AutoDeleteDays; set { if (!double.IsNaN(value) && (int)value != S.Storage.AutoDeleteDays) Update(s => s.Storage.AutoDeleteDays = (int)value); } }

    public string UsageText
    {
        get
        {
            long used = AppHost.Library.TotalBytes;
            var (free, total) = StorageManager.DriveSpace(S.Storage.ClipsFolder);
            string s = $"{Fmt.Bytes(used)} / {S.Storage.MaxStorageGb:0} GB · {Fmt.Count(AppHost.Library.Clips.Count)}";
            return total > 0 ? s + $" · {Strings.Format("Dash.FreeSpace", Fmt.Bytes(free))}" : s;
        }
    }

    // ------------------------------------------------------------------ performance

    public bool HardwareEncoding { get => S.Performance.HardwareEncoding; set => Update(s => s.Performance.HardwareEncoding = value); }
    public bool HighPriority { get => S.Performance.HighPriority; set => Update(s => s.Performance.HighPriority = value); }
    public List<string> BufferMemoryOptions { get; } = ["512 MB", "1 GB", "2 GB", "4 GB", "8 GB"];
    private static readonly int[] BufferMemoryValues = [512, 1024, 2048, 4096, 8192];
    public int BufferMemoryIndex
    {
        get { int i = Array.IndexOf(BufferMemoryValues, S.Performance.MaxBufferMemoryMb); return i < 0 ? 2 : i; }
        set { if (value >= 0) Update(s => s.Performance.MaxBufferMemoryMb = BufferMemoryValues[value]); }
    }

    public string BufferEstimateText
    {
        get
        {
            var st = AppHost.Engine.GetStatus();
            long bitrate = st.BitrateBps > 0 ? st.BitrateBps : EncoderCatalog.RecommendedBitrate(2560, 1440, S.Capture.Fps, S.Capture.Codec, S.Capture.Quality);
            if (S.Capture.BitrateMode == BitrateMode.Custom) bitrate = S.Capture.CustomBitrateMbps * 1_000_000L;
            double bytes = bitrate * 1.25 / 8 * (S.Capture.ClipLengthSeconds + 1);
            return Strings.Format("Set.BufferMemoryDesc", "≈ " + Fmt.Bytes(bytes));
        }
    }

    public string LiveCpu => Fmt.Percent(_perf.ProcessCpu);
    public string LiveRam => Fmt.Bytes(_perf.ProcessMemoryMb * 1024 * 1024);
    public string LiveGpu => Fmt.Percent(_perf.ProcessGpu);
    public string LiveSystem => $"System: CPU {Fmt.Percent(_perf.SystemCpu)} · GPU {Fmt.Percent(_perf.SystemGpu)}";

    public void UpdateLive()
    {
        _perf = AppHost.Perf.Sample();
        Raise(nameof(LiveCpu)); Raise(nameof(LiveRam)); Raise(nameof(LiveGpu)); Raise(nameof(LiveSystem)); Raise(nameof(UsageText));
        Raise(nameof(VoiceStatusText)); Raise(nameof(VoiceDetailText)); Raise(nameof(VoiceLevel));
        Raise(nameof(VoiceTesting)); Raise(nameof(VoiceTestButtonText));
        RaiseUpdate();
    }

    // ------------------------------------------------------------------ voice commands

    public System.Collections.ObjectModel.ObservableCollection<VoicePhraseItem> VoicePhrases { get; } = [];
    private string _newPhrase = "";
    private string _phraseError = "";
    public string NewPhrase { get => _newPhrase; set => Set(ref _newPhrase, value ?? ""); }
    public string PhraseError { get => _phraseError; private set => Set(ref _phraseError, value); }

    public bool VoiceEnabled
    {
        get => S.Voice.Enabled;
        set { if (value != S.Voice.Enabled) { Update(s => s.Voice.Enabled = value); Raise(); Raise(nameof(VoiceStatusText)); } }
    }

    public List<string> VoiceMicOptions => [Strings.Get("Set.VoiceMicDefault"), .. _inputs.Select(d => d.Name)];
    public int VoiceMicIndex
    {
        get { int i = _inputs.ToList().FindIndex(d => d.Id == S.Voice.DeviceId); return i < 0 ? 0 : i + 1; }
        set { if (value >= 0 && value != VoiceMicIndex) Update(s => s.Voice.DeviceId = value == 0 ? "" : _inputs[value - 1].Id); }
    }

    public List<string> VoiceSensitivityOptions { get; } = [Strings.Get("Set.VoiceLow"), Strings.Get("Set.VoiceMedium"), Strings.Get("Set.VoiceHigh")];
    public int VoiceSensitivityIndex { get => (int)S.Voice.Sensitivity; set { if (value >= 0) Update(s => s.Voice.Sensitivity = (VoiceSensitivity)value); } }

    public string VoiceStatusText
    {
        get
        {
            var st = AppHost.Voice.GetStatus();
            if (st.Testing) return st.Error ?? Strings.Get("Voice.StatusTesting");
            if (!st.Enabled) return Strings.Get("Voice.StatusOff");
            if (st.Error != null) return st.Error;
            if (st.Listening) return Strings.Format("Voice.StatusListening", st.DeviceName ?? "");
            return Strings.Get(AppHost.Engine.IsRecording ? "Voice.StatusStarting" : "Voice.StatusWaiting");
        }
    }

    /// <summary>Last command, or the results of the recognition test – never anything else that was said.</summary>
    public string VoiceDetailText
    {
        get
        {
            var st = AppHost.Voice.GetStatus();
            var parts = new List<string>();
            if (st.Testing || st.TestResults.Count > 0)
            {
                foreach (var r in st.TestResults)
                    parts.Add(Strings.Format(r.Accepted ? "Voice.TestOk" : "Voice.TestUnsure", r.Match.Phrase, Fmt.Percent(r.Match.Confidence * 100)));
                if (st.TestResults.Count == 0) parts.Add(Strings.Get("Voice.TestHint"));
                else if (st.TestResults.Any(r => !r.Accepted)) parts.Add(Strings.Get("Voice.TestAdvice"));
            }
            else if (st.LastMatch != null && st.LastMatchTime is { } t)
                parts.Add(Strings.Format("Voice.LastMatch", st.LastMatch.Phrase, t.ToString("T")));
            parts.Add(Strings.Get("Set.VoiceMemory"));
            return string.Join("\n", parts);
        }
    }

    public bool VoiceTesting => AppHost.Voice.IsTesting;
    public string VoiceTestButtonText => Strings.Get(VoiceTesting ? "Voice.TestStop" : "Voice.TestStart");

    public void ToggleVoiceTest()
    {
        if (AppHost.Voice.IsTesting) AppHost.Voice.StopTest(); else AppHost.Voice.StartTest();
        Raise(nameof(VoiceTesting)); Raise(nameof(VoiceTestButtonText)); Raise(nameof(VoiceStatusText)); Raise(nameof(VoiceDetailText));
    }

    public double VoiceLevel
    {
        get
        {
            float peak = AppHost.Voice.GetStatus().Level;
            return peak <= 0.0001f ? 0 : Math.Clamp((20 * Math.Log10(peak) + 60) / 60 * 100, 0, 100);
        }
    }

    public async Task LoadPhrasesAsync()
    {
        VoicePhrases.Clear();
        foreach (var p in S.Voice.Phrases) VoicePhrases.Add(new VoicePhraseItem(p));
        await RefreshPhraseStatusAsync();
    }

    private async Task RefreshPhraseStatusAsync()
    {
        var items = VoicePhrases.ToList();
        var infos = await AppHost.Voice.AnalyzeAsync(items.Select(i => i.Text));
        for (int i = 0; i < items.Count && i < infos.Count; i++)
        {
            items[i].Ok = infos[i].Supported;
            items[i].Status = infos[i].Supported ? infos[i].LanguageName : infos[i].Problem ?? Strings.Get("Voice.Unsupported");
        }
    }

    public async Task AddPhraseAsync()
    {
        string text = NewPhrase.Trim();
        PhraseError = "";
        if (text.Length == 0) return;
        if (text.Length > 60) { PhraseError = Strings.Get("Set.VoiceTooLong"); return; }
        if (S.Voice.Phrases.Any(p => string.Equals(p, text, StringComparison.CurrentCultureIgnoreCase)))
        {
            PhraseError = Strings.Get("Set.VoiceDuplicate");
            return;
        }
        var info = (await AppHost.Voice.AnalyzeAsync([text]))[0];
        if (!info.Supported) { PhraseError = info.Problem ?? Strings.Get("Voice.Unsupported"); return; }
        Update(s => s.Voice.Phrases = [.. s.Voice.Phrases, text]);
        VoicePhrases.Add(new VoicePhraseItem(text) { Ok = true, Status = info.LanguageName });
        NewPhrase = "";
    }

    public void RemovePhrase(VoicePhraseItem item)
    {
        Update(s => s.Voice.Phrases = s.Voice.Phrases.Where(p => p != item.Text).ToList());
        VoicePhrases.Remove(item);
        PhraseError = "";
    }

    // ------------------------------------------------------------------ Stream Deck

    public static string StreamDeckPluginPath => Path.Combine(AppContext.BaseDirectory, "StreamDeck", "Cliply.streamDeckPlugin");
    public bool StreamDeckPluginAvailable => File.Exists(StreamDeckPluginPath);

    public static bool StreamDeckAppInstalled =>
        File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Elgato", "StreamDeck", "StreamDeck.exe")) ||
        Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Elgato Systems GmbH\StreamDeck") != null;

    public string StreamDeckHint => !StreamDeckPluginAvailable ? Strings.Get("Set.StreamDeckMissing")
        : !StreamDeckAppInstalled ? Strings.Get("Set.StreamDeckNoApp") : "";

    public string ProbeText { get => _probeText; private set => Set(ref _probeText, value); }
    public bool IsProbing { get => _probing; private set { Set(ref _probing, value); Raise(nameof(CanProbe)); } }
    public bool CanProbe => !_probing;

    public async Task RunEncoderTestAsync()
    {
        IsProbing = true;
        ProbeText = "…";
        try
        {
            var monitor = DisplayEnumerator.FindMonitor(S.Capture.MonitorDevice);
            var adapter = monitor != null ? D3DContext.FindAdapterForMonitor(monitor.Handle) : null;
            var results = await Task.Run(() => EncoderProbe.Run(adapter, p => AppHost.Ui(() => ProbeText = p + " …")));
            var sb = new StringBuilder();
            foreach (var r in results)
                sb.AppendLine($"{(r.Usable ? "✓" : r.Opened ? "⚠" : "✗")}  {r.Label}{(r.Usable ? $"  ({r.Milliseconds:0} ms)" : $"  – {r.Error}")}");
            ProbeText = sb.ToString().TrimEnd();
            Raise(nameof(EncoderOptions)); Raise(nameof(EncoderIndex));
        }
        catch (Exception ex) { ProbeText = ex.Message; }
        finally { IsProbing = false; }
    }

    // ------------------------------------------------------------------ about

    public string VersionText => $"Cliply {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)} · FFmpeg {FFmpegRuntime.Version.Split('-')[0]} · .NET {Environment.Version}";

    // ------------------------------------------------------------------ updates

    public string UpdateStatusText
    {
        get
        {
            var u = AppHost.Updates;
            return u.State switch
            {
                Cliply.Core.Updates.UpdateState.Checking => Strings.Get("Update.Checking"),
                Cliply.Core.Updates.UpdateState.UpToDate => Strings.Format("Update.UpToDateVersion", u.Current),
                Cliply.Core.Updates.UpdateState.Available => Strings.Format("Update.AvailableShort", u.Available?.Version ?? ""),
                Cliply.Core.Updates.UpdateState.Downloading => Strings.Format("Update.Downloading", Fmt.Percent(u.Progress * 100)),
                Cliply.Core.Updates.UpdateState.Installing => Strings.Get("Update.Installing"),
                Cliply.Core.Updates.UpdateState.Error => u.Error ?? "",
                _ => Strings.Format("Update.Installed", u.Current),
            };
        }
    }

    /// <summary>What an update check does (privacy) – plus the notes of an available version.</summary>
    public string UpdateDetailText
    {
        get
        {
            string text = Strings.Get("Set.UpdatesDesc");
            if (AppHost.Updates.Available is { Notes.Length: > 0 } m) text = m.Notes + "\n\n" + text;
            return text;
        }
    }

    public bool UpdateDownloading => AppHost.Updates.State == Cliply.Core.Updates.UpdateState.Downloading;
    public double UpdateProgress => AppHost.Updates.Progress * 100;
    public bool UpdateButtonEnabled => !AppHost.Updates.IsBusy;
    public string UpdateButtonText => Strings.Get(AppHost.Updates.Available != null ? "Update.InstallNow" : "Update.CheckNow");

    public bool UpdateAutoCheck
    {
        get => S.Updates.AutoCheck;
        set { if (value != S.Updates.AutoCheck) Update(s => s.Updates.AutoCheck = value, nameof(UpdateAutoCheck)); }
    }

    public async Task CheckOrInstallUpdateAsync()
    {
        if (AppHost.Updates.Available != null) await AppHost.InstallUpdateAsync();
        else await AppHost.CheckForUpdatesAsync(notify: false);
        RaiseUpdate();
    }

    public void RaiseUpdate()
    {
        foreach (var p in new[] { nameof(UpdateStatusText), nameof(UpdateDetailText), nameof(UpdateDownloading), nameof(UpdateProgress),
                     nameof(UpdateButtonEnabled), nameof(UpdateButtonText) })
            Raise(p);
    }

    public string SystemText
    {
        get
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Windows {Environment.OSVersion.Version}");
            foreach (var a in D3DContext.EnumerateAdapters().Where(a => !a.IsSoftware)) sb.AppendLine($"GPU: {a.Name}");
            foreach (var m in _monitors) sb.AppendLine($"Monitor {m.Index + 1}: {m.FriendlyName} {m.Width}×{m.Height} @ {m.RefreshRate} Hz");
            return sb.ToString().TrimEnd();
        }
    }

    public string LogFolder => Log.Directory ?? "";

    public string BuildDiagnostics()
    {
        var sb = new StringBuilder();
        sb.AppendLine(VersionText);
        sb.AppendLine(SystemText);
        var st = AppHost.Engine.GetStatus();
        sb.AppendLine($"Engine: {st.State} {st.Width}x{st.Height}@{st.Fps} {st.Encoder} {st.Codec} hw={st.HardwareEncoder} zeroCopy={st.ZeroCopy} backend={st.Backend} audio={st.AudioTracks} error={st.Error}");
        sb.AppendLine($"Frames: {st.FramesEncoded} encoded, {st.FramesSkipped} skipped, {st.EncodeMs:0.0} ms");
        if (EncoderProbe.Results is { } results)
            foreach (var r in results) sb.AppendLine($"Probe: {r.Label} opened={r.Opened} verified={r.Verified} {r.Error}");
        foreach (var h in AppHost.HotkeyStatus) sb.AppendLine($"Hotkey {h.Action}: {h.Gesture} {(h.Success ? "ok" : h.Error)}");
        sb.AppendLine("--- Settings");
        sb.AppendLine(SettingsStore.Export(S));
        sb.AppendLine("--- Log (latest)");
        foreach (var e in Log.GetRecent().TakeLast(80)) sb.AppendLine(e.ToString());
        return Anonymizer.Apply(sb.ToString()); // meant to be passed on for help: no user name, also not in paths
    }
}

/// <summary>A voice command phrase in the settings list, with its recognition status.</summary>
public sealed class VoicePhraseItem : ObservableObject
{
    private string _status = Strings.Get("Voice.Checking");
    private bool _ok = true;
    public VoicePhraseItem(string text) => Text = text;
    public string Text { get; }
    public string Status { get => _status; set => Set(ref _status, value); }
    public bool Ok { get => _ok; set { if (Set(ref _ok, value)) Raise(nameof(Glyph)); } }
    public string Glyph => _ok ? "" : "";
}
