using System.Text.Json.Serialization;
using Cliply.Core.Media;

namespace Cliply.Core.Settings;

public enum ThemeMode { Dark, Light, System }
public enum CaptureMode { Monitor, Window }
public enum CaptureBackend { Auto, DesktopDuplication, WindowsGraphicsCapture }
public enum ResolutionPreset { P1080, P1440, Original }
public enum BitrateMode { Auto, Custom }
public enum VoiceSensitivity { Low, Medium, High }

public sealed class AppSettings
{
    public int Version { get; set; } = 1;
    public GeneralSettings General { get; set; } = new();
    public CaptureSettings Capture { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public HotkeySettings Hotkeys { get; set; } = new();
    public VoiceSettings Voice { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();
    public StorageSettings Storage { get; set; } = new();
    public PerformanceSettings Performance { get; set; } = new();
}

/// <summary>Voice commands: saying one of the phrases saves a clip (offline recognition, nothing is stored).</summary>
public sealed class VoiceSettings
{
    /// <summary>Off by default – listening to the microphone is opt-in.</summary>
    public bool Enabled { get; set; }
    public List<string> Phrases { get; set; } = ["Clip that"];
    /// <summary>Microphone used for listening; empty = recording microphone / Windows default.</summary>
    public string DeviceId { get; set; } = "";
    public VoiceSensitivity Sensitivity { get; set; } = VoiceSensitivity.Medium;
    public int CooldownSeconds { get; set; } = 3;
}

public sealed class GeneralSettings
{
    public string Language { get; set; } = "de";
    public ThemeMode Theme { get; set; } = ThemeMode.Dark;
    public bool Autostart { get; set; }
    public bool StartInBackground { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool RecordOnStartup { get; set; } = true;
    public bool PlaySaveSound { get; set; } = true;
    public bool ShowSaveNotification { get; set; }
    /// <summary>Welcome hint on the dashboard (set only for a brand-new installation, until it is closed).</summary>
    public bool ShowWelcome { get; set; }
}

public sealed class CaptureSettings
{
    public CaptureMode Mode { get; set; } = CaptureMode.Monitor;
    /// <summary>GDI device name (e.g. \\.\DISPLAY1); empty = primary monitor.</summary>
    public string MonitorDevice { get; set; } = "";
    public string WindowProcess { get; set; } = "";
    public string WindowTitle { get; set; } = "";
    public CaptureBackend Backend { get; set; } = CaptureBackend.Auto;
    public bool CaptureCursor { get; set; } = true;
    public ResolutionPreset Resolution { get; set; } = ResolutionPreset.P1440;
    public int Fps { get; set; } = 60;
    public int ClipLengthSeconds { get; set; } = 30;
    public EncoderKind Encoder { get; set; } = EncoderKind.Auto;
    public VideoCodec Codec { get; set; } = VideoCodec.H264;
    public QualityPreset Quality { get; set; } = QualityPreset.Balanced;
    public BitrateMode BitrateMode { get; set; } = BitrateMode.Auto;
    public int CustomBitrateMbps { get; set; } = 40;

    [JsonIgnore] public int TargetHeight => Resolution switch { ResolutionPreset.P1080 => 1080, ResolutionPreset.P1440 => 1440, _ => 0 };
}

public sealed class AudioSettings
{
    public bool SystemEnabled { get; set; } = true;
    /// <summary>WASAPI endpoint id; empty = Windows default output.</summary>
    public string SystemDeviceId { get; set; } = "";
    public int SystemVolume { get; set; } = 100;
    public bool MicEnabled { get; set; }
    public string MicDeviceId { get; set; } = "";
    public int MicVolume { get; set; } = 100;
    /// <summary>Track 1 = mix, plus separate system and microphone tracks.</summary>
    public bool SeparateTracks { get; set; }
}

public sealed class HotkeySettings
{
    public string SaveClip { get; set; } = "Alt+F10";
    public string TogglePause { get; set; } = "Alt+F9";
    public string ToggleRecording { get; set; } = "";
    public string CycleClipLength { get; set; } = "Alt+F8";
    public string ToggleVoice { get; set; } = "";
}

public sealed class StorageSettings
{
    public string ClipsFolder { get; set; } = DefaultClipsFolder;
    public double MaxStorageGb { get; set; } = 50;
    public bool AutoDeleteEnabled { get; set; }
    /// <summary>Delete clips older than this many days (0 = off). Only with AutoDeleteEnabled.</summary>
    public int AutoDeleteDays { get; set; }
    public ClipContainer Container { get; set; } = ClipContainer.Mp4;

    /// <summary>
    /// "Videos\Cliply" of the current Windows user. When Windows backs up "Videos" to OneDrive, the local
    /// "%USERPROFILE%\Videos" is used instead: otherwise every clip would be uploaded (filling the cloud storage
    /// and using upload bandwidth while playing). The folder can still be changed in the settings.
    /// </summary>
    [JsonIgnore]
    public static string DefaultClipsFolder
    {
        get
        {
            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrEmpty(videos) || IsInOneDrive(videos))
                videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
            return Path.Combine(videos, "Cliply");
        }
    }

    /// <summary>True when the path lies in a OneDrive folder (personal or work/school) and is synced to the cloud.</summary>
    public static bool IsInOneDrive(string path)
    {
        foreach (var variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            string? root = Environment.GetEnvironmentVariable(variable)?.TrimEnd('\\');
            if (!string.IsNullOrEmpty(root) &&
                (path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }
}

public sealed class UpdateSettings
{
    /// <summary>Look for a new version at most once a day (only the version number is requested).</summary>
    public bool AutoCheck { get; set; } = true;
    public DateTime LastCheckUtc { get; set; }
}

public sealed class PerformanceSettings
{
    public bool HardwareEncoding { get; set; } = true;
    public int MaxBufferMemoryMb { get; set; } = 2048;
    public bool HighPriority { get; set; } = true;
}

public static class SettingsOptions
{
    public static readonly int[] ClipLengths = [5, 10, 15, 20, 30, 45, 60, 120];
    public static readonly int[] FrameRates = [30, 60, 120, 144];

    public static int NextClipLength(int current)
    {
        int i = Array.IndexOf(ClipLengths, current);
        return ClipLengths[(i + 1) % ClipLengths.Length];
    }
}
