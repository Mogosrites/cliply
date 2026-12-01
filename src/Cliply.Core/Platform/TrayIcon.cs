using System.Runtime.InteropServices;
using Cliply.Core.Diagnostics;
using Cliply.Core.Interop;

namespace Cliply.Core.Platform;

public sealed record TrayMenuItem(string Text, Action? Action = null, bool Checked = false, bool Enabled = true,
    IReadOnlyList<TrayMenuItem>? Children = null, bool Bold = false)
{
    public static readonly TrayMenuItem Separator = new("-");
    public bool IsSeparator => Text == "-";
}

/// <summary>Notification-area icon with a native (dark-mode aware) context menu.</summary>
public sealed class TrayIcon : IDisposable
{
    private const uint WM_TRAY = Native.WM_APP + 10;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    private const uint NIN_SELECT = 0x400, NIN_KEYSELECT = 0x401;
    private const uint MF_STRING = 0, MF_SEPARATOR = 0x800, MF_CHECKED = 8, MF_GRAYED = 1, MF_POPUP = 0x10;
    private const uint TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 2, TPM_BOTTOMALIGN = 0x20;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATAW data);
    [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();

    private readonly MessageWindow _window;
    private IntPtr _icon;
    private string _tooltip;
    private bool _added;

    public Func<IReadOnlyList<TrayMenuItem>>? MenuProvider { get; set; }
    /// <summary>Raised on the message-window thread when the icon is clicked.</summary>
    public event Action? Activated;

    public TrayIcon(MessageWindow window, string iconPath, string tooltip)
    {
        _window = window;
        _tooltip = tooltip;
        _icon = LoadIcon(iconPath);
        _window.Message += OnMessage;
        _window.Invoke(Add);
    }

    /// <summary>0 = default, 1 = allow dark (follow system), 2 = force dark, 3 = force light.</summary>
    public void SetMenuTheme(int mode)
    {
        _window.Post(() =>
        {
            try { SetPreferredAppMode(mode); FlushMenuThemes(); } catch { /* undocumented API – cosmetic only */ }
        });
    }

    private static IntPtr LoadIcon(string path)
    {
        int size = Native.GetSystemMetrics(49); // SM_CXSMICON
        IntPtr icon = Native.LoadImageFromFile(IntPtr.Zero, path, 1 /* IMAGE_ICON */, size, size, 0x10 /* LR_LOADFROMFILE */);
        if (icon == IntPtr.Zero) Log.Warn("Tray", $"Icon could not be loaded: {path}");
        return icon;
    }

    private NOTIFYICONDATAW Data(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _window.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WM_TRAY,
        hIcon = _icon,
        szTip = _tooltip.Length > 127 ? _tooltip[..127] : _tooltip,
        szInfo = "",
        szInfoTitle = "",
    };

    private void Add()
    {
        var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        _added = Shell_NotifyIconW(NIM_ADD, ref d);
        d.uVersion = 4;
        Shell_NotifyIconW(NIM_SETVERSION, ref d);
    }

    public void Update(string? iconPath, string tooltip)
    {
        _window.Post(() =>
        {
            if (iconPath != null)
            {
                var old = _icon;
                _icon = LoadIcon(iconPath);
                if (old != IntPtr.Zero) Native.DestroyIcon(old);
            }
            _tooltip = tooltip;
            var d = Data(NIF_ICON | NIF_TIP | NIF_SHOWTIP);
            if (!Shell_NotifyIconW(NIM_MODIFY, ref d)) Add();
        });
    }

    public void ShowBalloon(string title, string text)
    {
        _window.Post(() =>
        {
            var d = Data(NIF_INFO);
            d.szInfoTitle = title.Length > 63 ? title[..63] : title;
            d.szInfo = text.Length > 255 ? text[..255] : text;
            d.dwInfoFlags = 0x4 | 0x20; // NIIF_USER | NIIF_LARGE_ICON
            d.hBalloonIcon = _icon;
            Shell_NotifyIconW(NIM_MODIFY, ref d);
        });
    }

    private bool OnMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == _window.TaskbarCreatedMessage && msg != 0)
        {
            Add(); // Explorer restarted
            return false;
        }
        if (msg != WM_TRAY) return false;
        uint evt = (uint)(lParam.ToInt64() & 0xFFFF);
        if (evt is NIN_SELECT or NIN_KEYSELECT or Native.WM_LBUTTONUP)
        {
            Activated?.Invoke();
        }
        else if (evt == Native.WM_CONTEXTMENU || evt == Native.WM_RBUTTONUP)
        {
            ShowMenu();
        }
        return true;
    }

    private void ShowMenu()
    {
        var items = MenuProvider?.Invoke();
        if (items == null || items.Count == 0) return;
        var actions = new Dictionary<uint, Action>();
        uint nextId = 100;
        IntPtr Build(IReadOnlyList<TrayMenuItem> list)
        {
            IntPtr menu = Native.CreatePopupMenu();
            foreach (var item in list)
            {
                if (item.IsSeparator) { Native.AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null); continue; }
                uint flags = MF_STRING | (item.Checked ? MF_CHECKED : 0) | (item.Enabled ? 0 : MF_GRAYED);
                if (item.Children is { Count: > 0 })
                {
                    IntPtr sub = Build(item.Children);
                    Native.AppendMenuW(menu, flags | MF_POPUP, (UIntPtr)sub.ToInt64(), item.Text);
                }
                else
                {
                    uint id = nextId++;
                    if (item.Action != null) actions[id] = item.Action;
                    Native.AppendMenuW(menu, flags, (UIntPtr)id, item.Text);
                }
            }
            return menu;
        }

        IntPtr root = Build(items);
        try
        {
            Native.GetCursorPos(out var pt);
            Native.SetForegroundWindow(_window.Handle);
            int cmd = Native.TrackPopupMenuEx(root, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, pt.X, pt.Y, _window.Handle, IntPtr.Zero);
            Native.PostMessageW(_window.Handle, Native.WM_NULL, IntPtr.Zero, IntPtr.Zero);
            if (cmd != 0 && actions.TryGetValue((uint)cmd, out var action))
                ThreadPool.QueueUserWorkItem(_ => { try { action(); } catch (Exception ex) { Log.Error("Tray", "Menu action failed", ex); } });
        }
        finally { Native.DestroyMenu(root); } // destroys submenus too
    }

    public void Dispose()
    {
        _window.Message -= OnMessage;
        try
        {
            _window.Invoke(() =>
            {
                if (_added) { var d = Data(0); Shell_NotifyIconW(NIM_DELETE, ref d); _added = false; }
                if (_icon != IntPtr.Zero) { Native.DestroyIcon(_icon); _icon = IntPtr.Zero; }
            });
        }
        catch { }
    }
}
