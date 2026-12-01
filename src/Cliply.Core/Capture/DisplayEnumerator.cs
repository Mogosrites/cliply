using System.Runtime.InteropServices;
using Cliply.Core.Interop;

namespace Cliply.Core.Capture;

public sealed record MonitorInfo(
    int Index, string DeviceName, string FriendlyName, IntPtr Handle,
    int X, int Y, int Width, int Height, int RefreshRate, bool IsPrimary)
{
    public string DisplayLabel => $"{Index + 1}: {FriendlyName} ({Width}×{Height}, {RefreshRate} Hz){(IsPrimary ? " – Hauptbildschirm" : "")}";
    public override string ToString() => DisplayLabel;
}

public sealed record WindowInfo(IntPtr Handle, string Title, string ProcessName, uint ProcessId)
{
    public string DisplayLabel => $"{Title} ({ProcessName})";
    public override string ToString() => DisplayLabel;
}

/// <summary>Enumerates monitors (with EDID friendly names) and capturable top-level windows.</summary>
public static unsafe class DisplayEnumerator
{
    public static IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var handles = new List<IntPtr>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Native.RECT _, IntPtr _) => { handles.Add(h); return true; }, IntPtr.Zero);
        var friendly = GetFriendlyNames();

        var result = new List<MonitorInfo>();
        foreach (var h in handles)
        {
            var mi = new Native.MONITORINFOEXW { cbSize = Marshal.SizeOf<Native.MONITORINFOEXW>() };
            if (!Native.GetMonitorInfoW(h, ref mi)) continue;
            var dm = new Native.DEVMODEW { dmSize = (ushort)Marshal.SizeOf<Native.DEVMODEW>() };
            int refresh = 60, width = mi.rcMonitor.Width, height = mi.rcMonitor.Height;
            if (Native.EnumDisplaySettingsW(mi.szDevice, Native.ENUM_CURRENT_SETTINGS, ref dm))
            {
                if (dm.dmDisplayFrequency > 1) refresh = (int)dm.dmDisplayFrequency;
                if (dm.dmPelsWidth > 0) { width = (int)dm.dmPelsWidth; height = (int)dm.dmPelsHeight; }
            }
            string name = friendly.TryGetValue(mi.szDevice, out var f) && !string.IsNullOrWhiteSpace(f) ? f : "Monitor";
            result.Add(new MonitorInfo(0, mi.szDevice, name, h, mi.rcMonitor.Left, mi.rcMonitor.Top, width, height, refresh,
                (mi.dwFlags & Native.MONITORINFOF_PRIMARY) != 0));
        }

        // Stable order: primary first, then left-to-right.
        return result.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.X).ThenBy(m => m.Y)
            .Select((m, i) => m with { Index = i }).ToList();
    }

    public static MonitorInfo? FindMonitor(string? deviceName)
    {
        var monitors = GetMonitors();
        if (!string.IsNullOrEmpty(deviceName))
        {
            var m = monitors.FirstOrDefault(x => string.Equals(x.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
            if (m != null) return m;
        }
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
    }

    public static MonitorInfo? MonitorForWindow(IntPtr hwnd)
    {
        IntPtr h = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        return GetMonitors().FirstOrDefault(m => m.Handle == h);
    }

    /// <summary>Visible, non-tool, non-cloaked top-level windows with a title.</summary>
    public static IReadOnlyList<WindowInfo> GetCapturableWindows()
    {
        var list = new List<WindowInfo>();
        IntPtr shell = Native.GetShellWindow();
        uint ownPid = (uint)Environment.ProcessId;
        Native.EnumWindows((hwnd, _) =>
        {
            if (hwnd == shell || !Native.IsWindowVisible(hwnd) || Native.IsWindowCloaked(hwnd)) return true;
            long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (Native.GetWindow(hwnd, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
            string title = Native.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == ownPid) return true;
            string process = ProcessName(pid);
            if (process.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                process.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) && title == "") return true;
            list.Add(new WindowInfo(hwnd, title, process, pid));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static string ProcessName(uint pid)
    {
        string? path = Native.GetProcessImagePath(pid);
        return path != null ? Path.GetFileNameWithoutExtension(path) : $"PID {pid}";
    }

    // ------------------------------------------------------------------ DisplayConfig (EDID names)

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathSourceInfo { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathTargetInfo
    {
        public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology; public uint rotation;
        public uint scaling; public uint refreshNum; public uint refreshDen; public uint scanLineOrdering; public int targetAvailable; public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo { public PathSourceInfo sourceInfo; public PathTargetInfo targetInfo; public uint flags; }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct ModeInfo { public uint infoType; public uint id; public LUID adapterId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader { public uint type; public uint size; public LUID adapterId; public uint id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceDeviceName
    {
        public DeviceInfoHeader header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetDeviceName
    {
        public DeviceInfoHeader header;
        public uint flags; public uint outputTechnology; public ushort edidManufactureId; public ushort edidProductCodeId; public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
    }

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PathInfo[] paths, ref uint numModes, [Out] ModeInfo[] modes, IntPtr topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName info);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName info);

    private static Dictionary<string, string> GetFriendlyNames()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            const uint QDC_ONLY_ACTIVE_PATHS = 2;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0) return map;
            var paths = new PathInfo[np];
            var modes = new ModeInfo[nm];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return map;
            for (int i = 0; i < np; i++)
            {
                var src = new SourceDeviceName();
                src.header.type = 1; // GET_SOURCE_NAME
                src.header.size = (uint)Marshal.SizeOf<SourceDeviceName>();
                src.header.adapterId = paths[i].sourceInfo.adapterId;
                src.header.id = paths[i].sourceInfo.id;
                if (DisplayConfigGetDeviceInfo(ref src) != 0) continue;

                var tgt = new TargetDeviceName();
                tgt.header.type = 2; // GET_TARGET_NAME
                tgt.header.size = (uint)Marshal.SizeOf<TargetDeviceName>();
                tgt.header.adapterId = paths[i].targetInfo.adapterId;
                tgt.header.id = paths[i].targetInfo.id;
                if (DisplayConfigGetDeviceInfo(ref tgt) != 0) continue;

                string name = tgt.monitorFriendlyDeviceName;
                if (string.IsNullOrWhiteSpace(name))
                    name = tgt.outputTechnology is 0x80000000 or 11 or 13 ? "Integrierter Bildschirm" : "Monitor";
                map[src.viewGdiDeviceName] = name;
            }
        }
        catch
        {
            // Friendly names are cosmetic only.
        }
        return map;
    }
}
