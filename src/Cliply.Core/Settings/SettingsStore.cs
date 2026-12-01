using System.Text.Json;
using System.Text.Json.Serialization;
using Cliply.Core.Diagnostics;

namespace Cliply.Core.Settings;

public sealed class SettingsChangedEventArgs(AppSettings oldSettings, AppSettings newSettings) : EventArgs
{
    public AppSettings Old { get; } = oldSettings;
    public AppSettings New { get; } = newSettings;
}

/// <summary>Loads/saves settings as JSON (atomic writes) and notifies about changes.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly object _lock = new();
    private AppSettings _current;

    public string FilePath { get; }
    public static string AppDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cliply");
    public static string LocalDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cliply");

    /// <summary>Raised after a change was saved (on the calling thread).</summary>
    public event EventHandler<SettingsChangedEventArgs>? Changed;

    public SettingsStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(AppDataDirectory, "settings.json");
        _current = Load();
    }

    /// <summary>A copy of the current settings (safe to read on any thread).</summary>
    public AppSettings Current
    {
        get { lock (_lock) return Clone(_current); }
    }

    public bool IsFirstRun { get; private set; }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
                Validate(s);
                return s;
            }
            IsFirstRun = true;
        }
        catch (Exception ex)
        {
            Log.Error("Settings", "Settings file is invalid – using defaults (a backup was kept).", ex);
            try { File.Copy(FilePath, FilePath + ".invalid.bak", overwrite: true); } catch { }
        }
        var defaults = new AppSettings();
        defaults.General.ShowWelcome = IsFirstRun;
        Validate(defaults);
        return defaults;
    }

    public void Update(Action<AppSettings> mutate)
    {
        AppSettings old, now;
        lock (_lock)
        {
            old = Clone(_current);
            now = Clone(_current);
            mutate(now);
            Validate(now);
            _current = now;
            SaveLocked(now);
        }
        Changed?.Invoke(this, new SettingsChangedEventArgs(old, Clone(now)));
    }

    public void Save()
    {
        lock (_lock) SaveLocked(_current);
    }

    private void SaveLocked(AppSettings s)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error("Settings", "Could not save settings", ex);
        }
    }

    public static AppSettings Clone(AppSettings s) => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s, Json), Json)!;

    public static string Export(AppSettings s) => JsonSerializer.Serialize(s, Json);

    /// <summary>Clamps every value to a supported range so a hand-edited file can never break the app.</summary>
    public static void Validate(AppSettings s)
    {
        s.General ??= new();
        s.Capture ??= new();
        s.Audio ??= new();
        s.Hotkeys ??= new();
        s.Voice ??= new();
        s.Updates ??= new();
        s.Storage ??= new();
        s.Performance ??= new();

        if (s.General.Language is not ("de" or "en")) s.General.Language = "de";
        var c = s.Capture;
        if (!SettingsOptions.FrameRates.Contains(c.Fps)) c.Fps = 60;
        if (!SettingsOptions.ClipLengths.Contains(c.ClipLengthSeconds))
            c.ClipLengthSeconds = SettingsOptions.ClipLengths.OrderBy(x => Math.Abs(x - c.ClipLengthSeconds)).First();
        c.CustomBitrateMbps = Math.Clamp(c.CustomBitrateMbps, 2, 200);
        c.MonitorDevice ??= "";
        c.WindowProcess ??= "";
        c.WindowTitle ??= "";

        var a = s.Audio;
        a.SystemVolume = Math.Clamp(a.SystemVolume, 0, 200);
        a.MicVolume = Math.Clamp(a.MicVolume, 0, 200);
        a.SystemDeviceId ??= "";
        a.MicDeviceId ??= "";

        var h = s.Hotkeys;
        h.SaveClip ??= "";
        h.TogglePause ??= "";
        h.ToggleRecording ??= "";
        h.CycleClipLength ??= "";
        h.ToggleVoice ??= "";

        s.Voice ??= new();
        var v = s.Voice;
        v.Phrases = (v.Phrases ?? []).Select(p => (p ?? "").Trim()).Where(p => p.Length is > 0 and <= 60)
            .Distinct(StringComparer.CurrentCultureIgnoreCase).Take(20).ToList();
        v.DeviceId ??= "";
        v.CooldownSeconds = Math.Clamp(v.CooldownSeconds, 1, 30);

        var st = s.Storage;
        if (string.IsNullOrWhiteSpace(st.ClipsFolder)) st.ClipsFolder = StorageSettings.DefaultClipsFolder;
        st.MaxStorageGb = Math.Clamp(st.MaxStorageGb, 1, 10_000);
        st.AutoDeleteDays = Math.Clamp(st.AutoDeleteDays, 0, 3650);

        s.Performance.MaxBufferMemoryMb = Math.Clamp(s.Performance.MaxBufferMemoryMb, 256, 16_384);
    }
}
