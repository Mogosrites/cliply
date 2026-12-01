using System.Runtime.InteropServices;
using System.Text;
using Cliply.Core.Diagnostics;
using Cliply.Core.Interop;
using Cliply.Core.Platform;
using Cliply.Core.Settings;

namespace Cliply.Core.Hotkeys;

public enum HotkeyAction { SaveClip = 1, TogglePause = 2, ToggleRecording = 3, CycleClipLength = 4, ToggleVoice = 5 }

/// <summary>A key combination, stored as text like "Ctrl+Alt+F10".</summary>
public readonly record struct HotkeyGesture(uint Modifiers, uint Key)
{
    private static readonly Dictionary<string, uint> Names = BuildNames();

    public bool IsEmpty => Key == 0;

    public static HotkeyGesture Parse(string? text) => TryParse(text, out var g) ? g : default;

    public static bool TryParse(string? text, out HotkeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        uint mods = 0, key = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "strg" or "control": mods |= Native.MOD_CONTROL; break;
                case "alt": mods |= Native.MOD_ALT; break;
                case "shift" or "umschalt": mods |= Native.MOD_SHIFT; break;
                case "win" or "windows": mods |= Native.MOD_WIN; break;
                default:
                    if (Names.TryGetValue(raw.ToLowerInvariant(), out var vk)) key = vk;
                    else if (raw.StartsWith("VK_", StringComparison.OrdinalIgnoreCase) &&
                             uint.TryParse(raw[3..], System.Globalization.NumberStyles.HexNumber, null, out var hex)) key = hex;
                    else return false;
                    break;
            }
        }
        if (key == 0) return false;
        gesture = new HotkeyGesture(mods, key);
        return true;
    }

    public override string ToString()
    {
        if (IsEmpty) return "";
        var parts = new List<string>();
        if ((Modifiers & Native.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((Modifiers & Native.MOD_ALT) != 0) parts.Add("Alt");
        if ((Modifiers & Native.MOD_SHIFT) != 0) parts.Add("Shift");
        if ((Modifiers & Native.MOD_WIN) != 0) parts.Add("Win");
        parts.Add(KeyToken(Key));
        return string.Join("+", parts);
    }

    /// <summary>Human readable, e.g. "Strg + Alt + F10" (German) or "Ctrl + Alt + F10".</summary>
    public string ToDisplayString(bool german = true)
    {
        if (IsEmpty) return german ? "Nicht belegt" : "Not set";
        var parts = new List<string>();
        if ((Modifiers & Native.MOD_CONTROL) != 0) parts.Add(german ? "Strg" : "Ctrl");
        if ((Modifiers & Native.MOD_ALT) != 0) parts.Add("Alt");
        if ((Modifiers & Native.MOD_SHIFT) != 0) parts.Add(german ? "Umschalt" : "Shift");
        if ((Modifiers & Native.MOD_WIN) != 0) parts.Add("Win");
        parts.Add(KeyDisplayName(Key));
        return string.Join(" + ", parts);
    }

    private static string KeyToken(uint vk)
    {
        foreach (var kv in Names) if (kv.Value == vk) return Capitalize(kv.Key);
        return $"VK_{vk:X2}";
    }

    public static string KeyDisplayName(uint vk)
    {
        foreach (var kv in Names) if (kv.Value == vk) return Capitalize(kv.Key);
        uint scan = Native.MapVirtualKeyW(vk, 0);
        var sb = new StringBuilder(64);
        if (scan != 0 && Native.GetKeyNameTextW((int)(scan << 16), sb, sb.Capacity) > 0) return sb.ToString();
        return $"Taste 0x{vk:X2}";
    }

    private static string Capitalize(string s) => s.Length switch
    {
        0 => s,
        _ when s.StartsWith("numpad") => "NumPad" + s[6..],
        _ when s == "pageup" => "PageUp",
        _ when s == "pagedown" => "PageDown",
        _ when s == "printscreen" => "PrintScreen",
        _ when s == "scrolllock" => "ScrollLock",
        _ => char.ToUpperInvariant(s[0]) + s[1..],
    };

    private static Dictionary<string, uint> BuildNames()
    {
        var d = new Dictionary<string, uint>();
        for (uint i = 1; i <= 24; i++) d[$"f{i}"] = 0x70 + i - 1;
        for (char c = 'a'; c <= 'z'; c++) d[c.ToString()] = (uint)char.ToUpperInvariant(c);
        for (int i = 0; i <= 9; i++) { d[i.ToString()] = (uint)('0' + i); d[$"numpad{i}"] = (uint)(0x60 + i); }
        d["space"] = 0x20; d["tab"] = 0x09; d["pause"] = 0x13; d["printscreen"] = 0x2C; d["scrolllock"] = 0x91;
        d["insert"] = 0x2D; d["delete"] = 0x2E; d["home"] = 0x24; d["end"] = 0x23; d["pageup"] = 0x21; d["pagedown"] = 0x22;
        d["left"] = 0x25; d["up"] = 0x26; d["right"] = 0x27; d["down"] = 0x28;
        d["multiply"] = 0x6A; d["add"] = 0x6B; d["subtract"] = 0x6D; d["decimal"] = 0x6E; d["divide"] = 0x6F;
        return d;
    }

    public static bool IsModifierKey(uint vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;
}

public sealed record HotkeyRegistration(HotkeyAction Action, HotkeyGesture Gesture, bool Success, string? Error);

/// <summary>
/// System-wide hotkeys via RegisterHotKey on the hidden message window. Works while games are
/// in the foreground and with Stream Deck "Hotkey" actions (simulated key presses).
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    private readonly MessageWindow _window;
    private readonly Dictionary<int, HotkeyAction> _registered = new();
    private readonly Dictionary<int, HotkeyGesture> _gestures = new();

    /// <summary>Raised on a thread-pool thread.</summary>
    public event Action<HotkeyAction>? Pressed;

    public HotkeyManager(MessageWindow window)
    {
        _window = window;
        _window.Message += OnMessage;
    }

    private bool OnMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != Native.WM_HOTKEY) return false;
        if (_registered.TryGetValue((int)wParam, out var action))
        {
            Log.Info("Hotkey", $"{action} pressed");
            ThreadPool.QueueUserWorkItem(_ => Pressed?.Invoke(action));
        }
        return true;
    }

    public IReadOnlyList<HotkeyRegistration> Apply(HotkeySettings settings)
    {
        return _window.Invoke(() =>
        {
            foreach (var id in _registered.Keys) Native.UnregisterHotKey(_window.Handle, id);
            _registered.Clear();
            _gestures.Clear();
            var results = new List<HotkeyRegistration>();
            foreach (var (action, text) in new[]
            {
                (HotkeyAction.SaveClip, settings.SaveClip), (HotkeyAction.TogglePause, settings.TogglePause),
                (HotkeyAction.ToggleRecording, settings.ToggleRecording), (HotkeyAction.CycleClipLength, settings.CycleClipLength),
                (HotkeyAction.ToggleVoice, settings.ToggleVoice),
            })
            {
                if (!HotkeyGesture.TryParse(text, out var g)) { results.Add(new HotkeyRegistration(action, default, true, null)); continue; }
                int id = (int)action;
                if (Native.RegisterHotKey(_window.Handle, id, g.Modifiers | Native.MOD_NOREPEAT, g.Key))
                {
                    _registered[id] = action;
                    _gestures[id] = g;
                    results.Add(new HotkeyRegistration(action, g, true, null));
                }
                else
                {
                    int err = Marshal.GetLastPInvokeError();
                    string reason = err == 1409 ? "bereits von einer anderen Anwendung belegt" : $"Fehler {err}";
                    Log.Warn("Hotkey", $"{action} ({g}) could not be registered: {reason}");
                    results.Add(new HotkeyRegistration(action, g, false, reason));
                }
            }
            return (IReadOnlyList<HotkeyRegistration>)results;
        });
    }

    /// <summary>Checks whether a combination is free (not used by another application).</summary>
    public bool IsAvailable(HotkeyGesture gesture, HotkeyAction? ownAction = null)
    {
        return _window.Invoke(() =>
        {
            int own = ownAction.HasValue ? (int)ownAction.Value : -1;
            bool hadOwn = own > 0 && _gestures.TryGetValue(own, out var ownGesture) && ownGesture == gesture;
            if (hadOwn) return true; // it is our own current registration
            const int testId = 0x7FF0;
            bool ok = Native.RegisterHotKey(_window.Handle, testId, gesture.Modifiers | Native.MOD_NOREPEAT, gesture.Key);
            if (ok) Native.UnregisterHotKey(_window.Handle, testId);
            return ok;
        });
    }

    public void Dispose()
    {
        try
        {
            _window.Invoke(() =>
            {
                foreach (var id in _registered.Keys) Native.UnregisterHotKey(_window.Handle, id);
                _registered.Clear();
            });
        }
        catch { }
        _window.Message -= OnMessage;
    }
}
