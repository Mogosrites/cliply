using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Cliply.Core.Diagnostics;
using Cliply.Core.Interop;

namespace Cliply.Core.Platform;

/// <summary>
/// Hidden top-level window with its own message loop thread. Receives global hotkeys,
/// tray icon callbacks, display changes and the "TaskbarCreated" broadcast – independent of
/// whether the main UI window exists.
/// </summary>
public sealed class MessageWindow : IDisposable
{
    private const uint WM_INVOKE = Native.WM_APP + 1;
    private readonly Thread _thread;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ManualResetEventSlim _ready = new();
    private Native.WndProc? _wndProc; // keep the delegate alive
    private IntPtr _hwnd;
    private int _threadId;
    private readonly string _className = "Cliply.MessageWindow." + Environment.ProcessId;

    public IntPtr Handle => _hwnd;
    public uint TaskbarCreatedMessage { get; private set; }

    /// <summary>Raised on the window thread for every message. Return true to mark it handled.</summary>
    public event Func<uint, IntPtr, IntPtr, bool>? Message;

    public MessageWindow()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Cliply.MessageWindow" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(5000);
        if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("Message window could not be created.");
    }

    public bool IsOnWindowThread => Environment.CurrentManagedThreadId == _threadId;

    /// <summary>Runs an action on the window thread and waits for it.</summary>
    public T Invoke<T>(Func<T> func)
    {
        if (IsOnWindowThread) return func();
        T result = default!;
        Exception? error = null;
        using var done = new ManualResetEventSlim();
        _queue.Enqueue(() =>
        {
            try { result = func(); }
            catch (Exception ex) { error = ex; }
            finally { done.Set(); }
        });
        Native.PostMessageW(_hwnd, WM_INVOKE, IntPtr.Zero, IntPtr.Zero);
        if (!done.Wait(5000)) throw new TimeoutException("Message window did not respond.");
        if (error != null) throw error;
        return result;
    }

    public void Invoke(Action action) => Invoke(() => { action(); return 0; });

    public void Post(Action action)
    {
        _queue.Enqueue(action);
        Native.PostMessageW(_hwnd, WM_INVOKE, IntPtr.Zero, IntPtr.Zero);
    }

    private void Run()
    {
        _threadId = Environment.CurrentManagedThreadId;
        _wndProc = WndProc;
        var wc = new Native.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = Native.GetModuleHandleW(null),
            lpszClassName = _className,
        };
        Native.RegisterClassExW(ref wc);
        TaskbarCreatedMessage = Native.RegisterWindowMessageW("TaskbarCreated");
        _hwnd = Native.CreateWindowExW(Native.WS_EX_TOOLWINDOW, _className, "Cliply", Native.WS_POPUP, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        _ready.Set();
        if (_hwnd == IntPtr.Zero) { Log.Error("Platform", $"CreateWindowEx failed: {Marshal.GetLastWin32Error()}"); return; }

        while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Native.TranslateMessage(ref msg);
            Native.DispatchMessageW(ref msg);
        }
        Native.UnregisterClassW(_className, wc.hInstance);
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_INVOKE)
        {
            while (_queue.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { Log.Error("Platform", "Message window action failed", ex); }
            }
            return IntPtr.Zero;
        }
        try
        {
            var handlers = Message;
            if (handlers != null)
            {
                foreach (Func<uint, IntPtr, IntPtr, bool> h in handlers.GetInvocationList())
                    if (h(msg, wParam, lParam)) return IntPtr.Zero;
            }
        }
        catch (Exception ex) { Log.Error("Platform", $"Message 0x{msg:X} handler failed", ex); }
        if (msg == Native.WM_DESTROY) { Native.PostQuitMessage(0); return IntPtr.Zero; }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            try { Invoke(() => Native.DestroyWindow(_hwnd)); } catch { }
            _hwnd = IntPtr.Zero;
        }
        _thread.Join(2000);
    }
}
