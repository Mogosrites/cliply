using System.Diagnostics;
using System.Text.Json;
using Cliply.App.Infrastructure;
using Cliply.Core.Clips;
using Cliply.Core.Diagnostics;
using Cliply.Core.Engine;
using Cliply.Core.Hotkeys;
using Cliply.Core.Platform;
using Cliply.Core.Settings;
using Microsoft.UI.Dispatching;

namespace Cliply.App;

/// <summary>
/// Application services. Lives for the whole process – independent of the main window, so
/// recording, hotkeys, tray and the control pipe keep working while the window is closed.
/// </summary>
public static class AppHost
{
    public static SettingsStore Settings { get; private set; } = null!;
    public static RecordingEngine Engine { get; private set; } = null!;
    public static ClipLibrary Library { get; private set; } = null!;
    public static PerfMonitor Perf { get; private set; } = null!;
    public static Cliply.Core.Voice.VoiceService Voice { get; private set; } = null!;
    public static Cliply.Core.Updates.UpdateService Updates { get; private set; } = null!;
    public static MessageWindow MessageWindow { get; private set; } = null!;
    public static HotkeyManager Hotkeys { get; private set; } = null!;
    public static TrayIcon? Tray { get; private set; }
    public static CommandServer? Commands { get; private set; }
    public static DispatcherQueue UiQueue { get; private set; } = null!;
    public static IReadOnlyList<HotkeyRegistration> HotkeyStatus { get; private set; } = [];
    public static string AssetsDirectory => Path.Combine(AppContext.BaseDirectory, "Assets");
    public static string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Cliply.exe");

    /// <summary>Raised on the UI thread whenever the clip list changes.</summary>
    public static event Action? ClipsChanged;
    /// <summary>Raised on the UI thread with user-facing messages (severity, title, text).</summary>
    public static event Action<InfoSeverity, string, string>? Message;
    /// <summary>Raised on the UI thread when hotkey registrations changed.</summary>
    public static event Action? HotkeysChanged;
    /// <summary>Raised on the UI thread when the update state changed (check, download progress …).</summary>
    public static event Action? UpdatesChanged;

    public enum InfoSeverity { Informational, Success, Warning, Error }

    private static bool _shownBackgroundHint;
    private static string? _lastTrayState;

    public static void Initialize(DispatcherQueue uiQueue, SettingsStore settings)
    {
        UiQueue = uiQueue;
        Settings = settings;
        Perf = new PerfMonitor();
        Library = new ClipLibrary(() => Settings.Current.Storage.ClipsFolder);
        Library.Changed += () => Ui(() => ClipsChanged?.Invoke());
        Engine = new RecordingEngine(Settings);
        Engine.ClipSaved += OnClipSaved;
        Engine.ClipSaveFailed += msg =>
        {
            if (Settings.Current.General.PlaySaveSound) SoundEffects.PlayError();
            Ui(() => Message?.Invoke(InfoSeverity.Error, Strings.Get("Notify.SaveFailed"), msg));
        };
        Engine.Notice += msg => Ui(() => Message?.Invoke(InfoSeverity.Warning, "Cliply", msg));
        Engine.StateChanged += _ => UpdateTray();
        Voice = new Cliply.Core.Voice.VoiceService(Settings, Engine);
        Voice.Recognized += m =>
        {
            _ = SaveClipAsync();
            Ui(() => Message?.Invoke(InfoSeverity.Informational, Strings.Get("Voice.Recognized"), $"„{m.Phrase}“ ({m.Confidence:P0})"));
        };
        Voice.Refresh();
        // CLIPLY_UPDATE_MANIFEST: test a release from a local server before publishing it. Safe – an update is
        // only installed with a valid signature of the release key, wherever the manifest comes from.
        Updates = new Cliply.Core.Updates.UpdateService(typeof(AppHost).Assembly.GetName().Version ?? new Version(0, 0, 0),
            Environment.GetEnvironmentVariable("CLIPLY_UPDATE_MANIFEST") is { Length: > 0 } testUrl ? testUrl : null);
        Updates.Changed += () => Ui(() => UpdatesChanged?.Invoke());

        MessageWindow = new MessageWindow();
        Hotkeys = new HotkeyManager(MessageWindow);
        Hotkeys.Pressed += OnHotkey;
        ApplyHotkeys();

        try
        {
            Tray = new TrayIcon(MessageWindow, Path.Combine(AssetsDirectory, "tray-stopped.ico"), "Cliply");
            Tray.MenuProvider = BuildTrayMenu;
            Tray.Activated += () => Ui(() => App.Current.ShowMainWindow());
            ApplyTrayTheme();
        }
        catch (Exception ex) { Log.Error("App", "Tray icon could not be created", ex); }

        Commands = new CommandServer(HandleCommandAsync);
        Settings.Changed += OnSettingsChanged;
        _ = Library.RefreshAsync();
        // The registry is the source of truth (the installer may have enabled autostart).
        bool autostart = Autostart.IsEnabled();
        if (autostart) Autostart.Set(true, ExecutablePath); // refresh the path in case Cliply was moved
        if (autostart != Settings.Current.General.Autostart) Settings.Update(s => s.General.Autostart = autostart);
    }

    /// <summary>
    /// Runs the encoder self-test once per GPU/driver/FFmpeg combination (cached for 30 days).
    /// If the encoder path that is currently recording turns out to produce wrong output,
    /// the recording restarts with the next working encoder.
    /// </summary>
    public static void RunStartupSelfTest()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var monitor = Cliply.Core.Capture.DisplayEnumerator.FindMonitor(Settings.Current.Capture.MonitorDevice);
                var adapter = monitor != null ? Cliply.Core.Capture.D3DContext.FindAdapterForMonitor(monitor.Handle) : null;
                if (adapter == null || Cliply.Core.Media.EncoderProbe.LoadCached(adapter)) return;
                await Task.Delay(4000);
                Cliply.Core.Media.EncoderProbe.Run(adapter);
                var current = Engine.CurrentEncoder;
                if (current != null && Cliply.Core.Media.EncoderProbe.IsKnownBroken(current.Encoder.Kind, current.Codec, current.UseD3D11))
                    await Engine.RestartAsync("encoder self-test failed for the active encoder");
            }
            catch (Exception ex) { Log.Error("App", "Encoder self-test failed", ex); }
        });
    }

    public static void Ui(Action action)
    {
        if (UiQueue.HasThreadAccess) action();
        else UiQueue.TryEnqueue(() => action());
    }

    // ------------------------------------------------------------------ updates

    /// <summary>
    /// Looks for a new version at most once a day (if enabled). Only "latest.json" is requested from the
    /// Cliply releases on GitHub – nothing about the user or the recordings is sent.
    /// </summary>
    public static void StartUpdateChecks(string[] args)
    {
        int i = Array.FindIndex(args, a => a.Equals("--updated", StringComparison.OrdinalIgnoreCase));
        if (i >= 0)
        {
            Cliply.Core.Updates.UpdateService.CleanupDownloads();
            string text = Strings.Format("Update.Done", Updates.Current);
            Log.Info("Update", $"Now running version {Updates.Current}");
            Tray?.ShowBalloon("Cliply", text);
            Ui(() => Message?.Invoke(InfoSeverity.Success, "Cliply", text));
        }
        i = Array.FindIndex(args, a => a.Equals("--update-failed", StringComparison.OrdinalIgnoreCase));
        if (i >= 0)
        {
            string reason = i + 1 < args.Length ? args[i + 1] : "";
            string text = Strings.Format("Update.Failed", Updates.Current, reason);
            Log.Warn("Update", $"Update failed, still on {Updates.Current}: {reason}");
            Tray?.ShowBalloon("Cliply", text);
            Ui(() => Message?.Invoke(InfoSeverity.Warning, "Cliply", text));
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(45));
            // the setup that just installed this version is finished by now – remove downloaded setups
            Cliply.Core.Updates.UpdateService.CleanupDownloads();
            while (!App.Current.IsExiting)
            {
                var s = Settings.Current.Updates;
                if (s.AutoCheck && DateTime.UtcNow - s.LastCheckUtc > TimeSpan.FromHours(23)) await CheckForUpdatesAsync(notify: true);
                await Task.Delay(TimeSpan.FromHours(1));
            }
        });
    }

    public static async Task<Cliply.Core.Updates.UpdateManifest?> CheckForUpdatesAsync(bool notify)
    {
        var m = await Updates.CheckAsync();
        if (Updates.State != Cliply.Core.Updates.UpdateState.Error) Settings.Update(s => s.Updates.LastCheckUtc = DateTime.UtcNow);
        if (m != null && notify)
        {
            string text = Strings.Format("Update.Available", m.Version);
            Tray?.ShowBalloon("Cliply", text);
            Ui(() => Message?.Invoke(InfoSeverity.Informational, "Cliply", text));
        }
        return m;
    }

    /// <summary>Downloads and verifies the new version, then hands over to the setup, which restarts Cliply.</summary>
    public static async Task<string?> InstallUpdateAsync()
    {
        try
        {
            var m = Updates.Available ?? await Updates.CheckAsync();
            if (m == null) return Updates.Error ?? Strings.Get("Update.UpToDate");
            string setup = await Updates.DownloadAsync(m);
            Ui(() => Message?.Invoke(InfoSeverity.Informational, "Cliply", Strings.Get("Update.Installing")));
            Updates.StartInstaller(setup); // the setup closes Cliply, installs and starts the new version
            return null;
        }
        catch (Cliply.Core.Updates.UpdateException ex) { return ex.Message; }
    }

    // ------------------------------------------------------------------ actions

    public static Task<ClipSavedInfo?> SaveClipAsync(int? seconds = null) => Engine.SaveClipAsync(seconds);

    public static void TogglePause() => Engine.TogglePause();

    public static Task ToggleRecordingAsync() => Engine.ToggleRecordingAsync();

    public static void CycleClipLength()
    {
        int next = Engine.CycleClipLength();
        if (Settings.Current.General.PlaySaveSound) SoundEffects.PlaySaved();
        Tray?.ShowBalloon(Strings.Get("Dash.ClipLength"), Strings.Format("Seconds", next));
    }

    public static void ToggleVoice()
    {
        Voice.Toggle();
        bool on = Voice.IsEnabled;
        Tray?.ShowBalloon("Cliply", Strings.Get(on ? "Voice.On" : "Voice.Off"));
        Ui(() => Message?.Invoke(InfoSeverity.Informational, "Cliply", Strings.Get(on ? "Voice.On" : "Voice.Off")));
    }

    public static void OpenClipsFolder()
    {
        string folder = Settings.Current.Storage.ClipsFolder;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    public static void OpenExternally(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("App", $"Could not open {path}: {ex.Message}"); }
    }

    public static void ApplyHotkeys()
    {
        HotkeyStatus = Hotkeys.Apply(Settings.Current.Hotkeys);
        foreach (var r in HotkeyStatus.Where(r => !r.Success))
            Ui(() => Message?.Invoke(InfoSeverity.Warning, "Hotkey", $"{r.Gesture.ToDisplayString(Strings.IsGerman)}: {r.Error}"));
        Ui(() => HotkeysChanged?.Invoke());
    }

    /// <summary>Temporarily releases all hotkeys (while the user records a new combination).</summary>
    public static void SuspendHotkeys() => Hotkeys.Apply(new HotkeySettings { SaveClip = "", TogglePause = "", ToggleRecording = "", CycleClipLength = "" });

    public static string SaveHotkeyText => HotkeyGesture.Parse(Settings.Current.Hotkeys.SaveClip).ToDisplayString(Strings.IsGerman);

    private static void OnHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.SaveClip: _ = SaveClipAsync(); break;
            case HotkeyAction.TogglePause: TogglePause(); break;
            case HotkeyAction.ToggleRecording: _ = ToggleRecordingAsync(); break;
            case HotkeyAction.CycleClipLength: CycleClipLength(); break;
            case HotkeyAction.ToggleVoice: ToggleVoice(); break;
        }
    }

    private static async void OnClipSaved(ClipSavedInfo info)
    {
        var settings = Settings.Current;
        if (settings.General.PlaySaveSound) SoundEffects.PlaySaved();
        if (settings.General.ShowSaveNotification)
            Tray?.ShowBalloon(Strings.Get("Notify.Saved"), $"{Path.GetFileName(info.Path)} · {info.DurationSeconds:0} s");
        try
        {
            await Library.AddAsync(info.Path);
            await Task.Run(() => StorageManager.Enforce(Library, settings.Storage, info.Path));
        }
        catch (Exception ex) { Log.Error("App", "Post-save processing failed", ex); }
        Ui(() => Message?.Invoke(InfoSeverity.Success, Strings.Get("Notify.Saved"), Path.GetFileName(info.Path)));
    }

    private static void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (JsonSerializer.Serialize(e.Old.Hotkeys) != JsonSerializer.Serialize(e.New.Hotkeys)) ApplyHotkeys();
        if (e.Old.General.Autostart != e.New.General.Autostart) SyncAutostart(e.New.General.Autostart);
        if (e.Old.General.Theme != e.New.General.Theme) { ApplyTrayTheme(); Ui(() => App.Current.ApplyTheme()); }
        if (e.Old.Storage.ClipsFolder != e.New.Storage.ClipsFolder) _ = Library.RefreshAsync();
        if (e.Old.Storage.AutoDeleteEnabled != e.New.Storage.AutoDeleteEnabled || e.Old.Storage.MaxStorageGb != e.New.Storage.MaxStorageGb ||
            e.Old.Storage.AutoDeleteDays != e.New.Storage.AutoDeleteDays)
            _ = Task.Run(() => StorageManager.Enforce(Library, e.New.Storage));
        if (e.Old.Capture.ClipLengthSeconds != e.New.Capture.ClipLengthSeconds) UpdateTray();
    }

    private static void SyncAutostart(bool enabled)
    {
        if (Autostart.IsEnabled() != enabled) Autostart.Set(enabled, ExecutablePath);
    }

    // ------------------------------------------------------------------ tray

    private static void ApplyTrayTheme()
    {
        var theme = Settings.Current.General.Theme;
        Tray?.SetMenuTheme(theme switch { ThemeMode.Dark => 2, ThemeMode.Light => 3, _ => 1 });
    }

    public static void UpdateTray()
    {
        if (Tray == null) return;
        var state = Engine.State;
        int length = Settings.Current.Capture.ClipLengthSeconds;
        string icon = state switch
        {
            EngineState.Recording => "tray-recording.ico",
            EngineState.Paused => "tray-paused.ico",
            _ => "tray-stopped.ico",
        };
        string tip = state switch
        {
            EngineState.Recording => Strings.Format("Tray.Tooltip.Recording", length),
            EngineState.Paused => Strings.Get("Tray.Tooltip.Paused"),
            _ => Strings.Get("Tray.Tooltip.Stopped"),
        };
        string key = icon + tip;
        if (key == _lastTrayState) return;
        _lastTrayState = key;
        Tray.Update(Path.Combine(AssetsDirectory, icon), tip);
    }

    private static IReadOnlyList<TrayMenuItem> BuildTrayMenu()
    {
        var state = Engine.State;
        bool active = state is EngineState.Recording or EngineState.Paused;
        int current = Settings.Current.Capture.ClipLengthSeconds;
        string saveText = Strings.Get("Tray.Save");
        var hk = HotkeyGesture.Parse(Settings.Current.Hotkeys.SaveClip);
        if (!hk.IsEmpty) saveText += "\t" + hk.ToDisplayString(Strings.IsGerman);
        return
        [
            new TrayMenuItem(saveText, () => _ = SaveClipAsync(), Enabled: active, Bold: true),
            new TrayMenuItem(Strings.Get(state == EngineState.Paused ? "Tray.Resume" : "Tray.Pause"), TogglePause, Enabled: active),
            new TrayMenuItem(Strings.Get(active ? "Tray.Stop" : "Tray.Start"), () => _ = ToggleRecordingAsync()),
            new TrayMenuItem(Strings.Get("Tray.Voice"), ToggleVoice, Checked: Voice.IsEnabled),
            new TrayMenuItem(Strings.Get("Tray.Length"), Children: SettingsOptions.ClipLengths
                .Select(s => new TrayMenuItem(Strings.Format("Seconds", s), () => Engine.SetClipLength(s), Checked: s == current)).ToList()),
            TrayMenuItem.Separator,
            new TrayMenuItem(Strings.Get("Tray.Open"), () => Ui(() => App.Current.ShowMainWindow())),
            new TrayMenuItem(Strings.Get("Tray.OpenFolder"), OpenClipsFolder),
            .. (Updates.Available is { } update && !Updates.IsBusy
                ? [new TrayMenuItem(Strings.Format("Tray.Update", update.Version), () => _ = InstallUpdateAsync(), Bold: true)]
                : Array.Empty<TrayMenuItem>()),
            TrayMenuItem.Separator,
            new TrayMenuItem(Strings.Get("Tray.Exit"), () => Ui(() => App.Current.ExitApplication())),
        ];
    }

    public static void ShowBackgroundHintOnce()
    {
        if (_shownBackgroundHint) return;
        _shownBackgroundHint = true;
        Tray?.ShowBalloon("Cliply", Strings.Get("Tray.Background"));
    }

    // ------------------------------------------------------------------ control pipe (CLI, Stream Deck, second instance)

    private static async Task<string> HandleCommandAsync(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts[0].TrimStart('-').ToLowerInvariant();
        int? arg = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : null;
        switch (cmd)
        {
            case "save" or "save-clip":
                var info = await SaveClipAsync(arg);
                return info != null ? "ok " + info.Path : "error save failed";
            case "pause": Engine.Pause(); return "ok";
            case "resume": Engine.Resume(); return "ok";
            case "toggle-pause": TogglePause(); return "ok";
            case "start": await Engine.StartAsync(); return "ok";
            case "stop": await Engine.StopAsync(); return "ok";
            case "toggle-recording": await ToggleRecordingAsync(); return "ok";
            case "length" or "clip-length":
                if (arg is int len && SettingsOptions.ClipLengths.Contains(len)) { Engine.SetClipLength(len); return "ok"; }
                return "error valid lengths: " + string.Join(",", SettingsOptions.ClipLengths);
            case "cycle-length": CycleClipLength(); return "ok";
            case "voice-on": Voice.SetEnabled(true); return "ok";
            case "voice-off": Voice.SetEnabled(false); return "ok";
            case "toggle-voice": ToggleVoice(); return "ok";
            case "show": Ui(() => App.Current.ShowMainWindow()); return "ok";
            case "quit" or "exit": Ui(() => App.Current.ExitApplication()); return "ok";
            case "update-check":
                var available = await CheckForUpdatesAsync(notify: false);
                return JsonSerializer.Serialize(new { current = Updates.Current.ToString(), available = available?.Version, error = Updates.Error });
            case "update-install":
                return await InstallUpdateAsync() is { } failure ? "error " + failure : "ok";
            case "status":
                var s = Engine.GetStatus();
                return JsonSerializer.Serialize(new
                {
                    version = Updates.Current.ToString(),
                    state = s.State.ToString(), bufferSeconds = Math.Round(s.BufferedSeconds, 1), clipLength = s.ClipLengthSeconds,
                    width = s.Width, height = s.Height, fps = s.Fps, encoder = s.Encoder, codec = s.Codec, error = s.Error,
                    voice = Voice.IsEnabled, voiceListening = Voice.GetStatus().Listening,
                });
            case "navigate":
                string page = parts.Length > 1 ? parts[1].ToLowerInvariant() : "dashboard";
                string? section = parts.Length > 2 ? parts[2].ToLowerInvariant() : null;
                Ui(() => { App.Current.ShowMainWindow(); App.Current.MainWindow?.NavigateTo(page, section); });
                return "ok";
            default: return "error unknown command";
        }
    }

    public static void Shutdown()
    {
        try { Commands?.Dispose(); } catch { }
        try { Tray?.Dispose(); } catch { }
        try { Hotkeys?.Dispose(); } catch { }
        try { Voice?.Dispose(); } catch { }
        try { Engine?.Dispose(); } catch (Exception ex) { Log.Error("App", "Engine shutdown failed", ex); }
        try { Library?.Dispose(); } catch { }
        try { Perf?.Dispose(); } catch { }
        try { MessageWindow?.Dispose(); } catch { }
        Log.Info("App", "Cliply exited.");
        Log.Flush();
    }
}
