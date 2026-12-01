using System.Diagnostics;
using System.Text.RegularExpressions;
using Cliply.Core.Interop;

namespace Cliply.Core.Clips;

/// <summary>
/// Determines a friendly name for the application in the foreground (used for clip file names,
/// e.g. VALORANT-Win64-Shipping.exe → "Valorant"). Remembers the last foreground app that is
/// not Cliply itself, so saving from Cliply's own window still names the game correctly.
/// </summary>
public static partial class GameDetector
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VALORANT-Win64-Shipping"] = "Valorant",
        ["cs2"] = "Counter-Strike 2",
        ["csgo"] = "CS GO",
        ["FortniteClient-Win64-Shipping"] = "Fortnite",
        ["r5apex"] = "Apex Legends",
        ["r5apex_dx12"] = "Apex Legends",
        ["League of Legends"] = "League of Legends",
        ["RocketLeague"] = "Rocket League",
        ["Overwatch"] = "Overwatch 2",
        ["GTA5"] = "GTA V",
        ["GTA5_Enhanced"] = "GTA V",
        ["PlayGTAV"] = "GTA V",
        ["RainbowSix"] = "Rainbow Six Siege",
        ["RainbowSix_Vulkan"] = "Rainbow Six Siege",
        ["RainbowSix_DX12"] = "Rainbow Six Siege",
        ["Minecraft.Windows"] = "Minecraft",
        ["dota2"] = "Dota 2",
        ["cod"] = "Call of Duty",
        ["ModernWarfare"] = "Call of Duty",
        ["BlackOps6"] = "Call of Duty",
        ["Marvel-Win64-Shipping"] = "Marvel Rivals",
        ["destiny2"] = "Destiny 2",
        ["TslGame"] = "PUBG",
        ["eldenring"] = "Elden Ring",
        ["Cyberpunk2077"] = "Cyberpunk 2077",
        ["Warframe.x64"] = "Warframe",
        ["EscapeFromTarkov"] = "Escape from Tarkov",
        ["project8"] = "Deadlock",
        ["deadlock"] = "Deadlock",
        ["bf6"] = "Battlefield 6",
        ["bf2042"] = "Battlefield 2042",
        ["FC25"] = "EA FC 25",
        ["FC26"] = "EA FC 26",
        ["RobloxPlayerBeta"] = "Roblox",
        ["Palworld-Win64-Shipping"] = "Palworld",
        ["helldivers2"] = "Helldivers 2",
        ["TheFinals"] = "The Finals",
        ["Discovery"] = "The Finals",
        ["ForzaHorizon5"] = "Forza Horizon 5",
        ["witcher3"] = "The Witcher 3",
        ["RDR2"] = "Red Dead Redemption 2",
        ["javaw"] = "Minecraft",
        ["chrome"] = "Chrome",
        ["msedge"] = "Edge",
        ["firefox"] = "Firefox",
        ["Discord"] = "Discord",
        ["explorer"] = "Desktop",
        ["ShellExperienceHost"] = "Desktop",
        ["StartMenuExperienceHost"] = "Desktop",
        ["SearchHost"] = "Desktop",
        ["LockApp"] = "Desktop",
    };

    private static readonly string OwnProcess = Process.GetCurrentProcess().ProcessName;
    private static string _lastExternal = "Desktop";

    /// <summary>Call periodically (e.g. every 2 s) so the last real foreground app is known.</summary>
    public static void TrackForeground()
    {
        var name = Identify(Native.GetForegroundWindow(), out bool own);
        if (!own && name != null) _lastExternal = name;
    }

    /// <summary>Name for a clip: the given window's app, otherwise the foreground app.</summary>
    public static string Detect(IntPtr preferredWindow = default)
    {
        if (preferredWindow != IntPtr.Zero && Native.IsWindow(preferredWindow))
        {
            var n = Identify(preferredWindow, out bool ownWindow);
            if (n != null && !ownWindow) return n;
        }
        var name = Identify(Native.GetForegroundWindow(), out bool own);
        if (own || name == null) return _lastExternal;
        _lastExternal = name;
        return name;
    }

    private static string? Identify(IntPtr hwnd, out bool own)
    {
        own = false;
        if (hwnd == IntPtr.Zero) return null;
        string cls = Native.GetClassName(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return "Desktop";

        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId) { own = true; return null; }
        string? path = Native.GetProcessImagePath(pid);
        if (path == null) return null;
        string exe = Path.GetFileNameWithoutExtension(path);
        if (exe.Equals(OwnProcess, StringComparison.OrdinalIgnoreCase) || exe.Equals("Cliply", StringComparison.OrdinalIgnoreCase)) { own = true; return null; }
        if (Known.TryGetValue(exe, out var known)) return known;

        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            string? candidate = !string.IsNullOrWhiteSpace(info.ProductName) && info.ProductName.Length <= 40 ? info.ProductName
                : !string.IsNullOrWhiteSpace(info.FileDescription) && info.FileDescription.Length <= 40 ? info.FileDescription : null;
            if (candidate != null && !candidate.Contains("Microsoft® Windows®", StringComparison.Ordinal)) return Clean(candidate);
        }
        catch { }
        return Clean(ShippingSuffix().Replace(exe, ""));
    }

    private static string Clean(string s)
    {
        s = s.Replace("™", "").Replace("®", "").Replace("©", "").Trim();
        return s.Length == 0 ? "Clip" : s;
    }

    [GeneratedRegex(@"(-Win64-Shipping|-Win32-Shipping|_x64|\.x64|-Win64)$", RegexOptions.IgnoreCase)]
    private static partial Regex ShippingSuffix();
}

/// <summary>Clip file naming: Game_yyyy-MM-dd_HH-mm-ss.mp4 (unique, filesystem-safe).</summary>
public static partial class ClipNaming
{
    public static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(ch => invalid.Contains(ch) ? ' ' : ch).ToArray();
        string s = MultiSpace().Replace(new string(chars), " ").Trim().Trim('.');
        if (s.Length > 48) s = s[..48].Trim();
        return s.Length == 0 ? "Clip" : s;
    }

    public static string CreatePath(string folder, string game, DateTime time, string extension)
    {
        Directory.CreateDirectory(folder);
        string baseName = $"{SanitizeName(game)}_{time:yyyy-MM-dd}_{time:HH-mm-ss}";
        string path = Path.Combine(folder, baseName + extension);
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{baseName}_{i}{extension}");
        return path;
    }

    /// <summary>Extracts the game name from "Game_yyyy-MM-dd_HH-mm-ss" (null if the pattern does not match).</summary>
    public static string? GameFromFileName(string fileNameWithoutExtension)
    {
        var m = Pattern().Match(fileNameWithoutExtension);
        return m.Success ? m.Groups[1].Value : null;
    }

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpace();

    [GeneratedRegex(@"^(.+)_(\d{4}-\d{2}-\d{2})_(\d{2}-\d{2}-\d{2})(_\d+)?$")]
    private static partial Regex Pattern();
}
