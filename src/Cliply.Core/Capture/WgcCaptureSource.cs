using System.Runtime.InteropServices;
using Cliply.Core.Diagnostics;
using Cliply.Core.Interop;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;

namespace Cliply.Core.Capture;

public enum CaptureTargetKind { Monitor, Window }

public sealed record CaptureTarget(CaptureTargetKind Kind, IntPtr Handle, string Description, int RefreshRate);

/// <summary>
/// Windows Graphics Capture source. Every arriving frame is copied (on the GPU) into a
/// "latest frame" texture which the encoder pacer reads at a fixed rate.
/// The capture is never restarted for clip saving.
/// </summary>
public sealed class WgcCaptureSource : IDisposable
{
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static int _borderlessRequested;

    private readonly D3DContext _d3d;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private SizeInt32 _poolSize;
    private ID3D11Texture2D? _latest;
    private int _latestWidth, _latestHeight;
    private long _frameCount;
    private long _lastFrameTicks;
    private volatile bool _disposed;

    public CaptureTarget Target { get; }
    public int Width => _item.Size.Width;
    public int Height => _item.Size.Height;
    public long FramesArrived => Interlocked.Read(ref _frameCount);
    /// <summary>Environment.TickCount64 of the last delivered frame (0 = none yet).</summary>
    public long LastFrameTicks => Interlocked.Read(ref _lastFrameTicks);
    /// <summary>Raised when the captured monitor/window disappears.</summary>
    public event Action? Closed;

    public static bool IsSupported
    {
        get { try { return GraphicsCaptureSession.IsSupported(); } catch { return false; } }
    }

    public WgcCaptureSource(D3DContext d3d, CaptureTarget target, bool captureCursor, int fps)
    {
        _d3d = d3d;
        Target = target;
        Native.CoInitializeEx(IntPtr.Zero, Native.COINIT_MULTITHREADED);
        _item = CreateItem(target.Handle, target.Kind == CaptureTargetKind.Monitor);
        _item.Closed += (_, _) => { if (!_disposed) { Log.Warn("Capture", $"Capture item closed: {target.Description}"); Closed?.Invoke(); } };
        _poolSize = _item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(d3d.WinRTDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        _pool.FrameArrived += OnFrameArrived;
        _session = _pool.CreateCaptureSession(_item);
        ConfigureSession(captureCursor, fps);
        _session.StartCapture();
        Log.Info("Capture", $"WGC started: {target.Description} ({_poolSize.Width}x{_poolSize.Height}), cursor={captureCursor}");
    }

    private void ConfigureSession(bool captureCursor, int fps)
    {
        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
                _session.IsCursorCaptureEnabled = captureCursor;
        }
        catch (Exception ex) { Log.Warn("Capture", $"IsCursorCaptureEnabled: {ex.Message}"); }

        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
                _session.IsBorderRequired = false;
        }
        catch (Exception ex) { Log.Info("Capture", $"Borderless capture not available: {ex.Message}"); }

        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "MinUpdateInterval"))
                _session.MinUpdateInterval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / Math.Max(1, fps) * 9 / 10);
        }
        catch (Exception ex) { Log.Debug("Capture", $"MinUpdateInterval: {ex.Message}"); }
    }

    /// <summary>Asks Windows (once per process) to allow capture without the yellow border (Windows 11).</summary>
    public static async Task RequestBorderlessAccessAsync()
    {
        if (Interlocked.Exchange(ref _borderlessRequested, 1) == 1) return;
        try
        {
            if (!ApiInformation.IsTypePresent("Windows.Graphics.Capture.GraphicsCaptureAccess")) return;
            var task = GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless).AsTask();
            if (await Task.WhenAny(task, Task.Delay(3000)) == task)
                Log.Info("Capture", $"Borderless capture access: {task.Result}");
        }
        catch (Exception ex) { Log.Info("Capture", $"Borderless access request failed: {ex.Message}"); }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_disposed) return;
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;
            var content = frame.ContentSize;
            bool resized = content.Width != _poolSize.Width || content.Height != _poolSize.Height;

            if (content.Width >= 2 && content.Height >= 2)
            {
                using var texture = GetTexture(frame.Surface);
                var desc = texture.Description;
                int w = Math.Min(content.Width, (int)desc.Width) & ~1;
                int h = Math.Min(content.Height, (int)desc.Height) & ~1;
                lock (_d3d.Lock)
                {
                    if (_disposed) return;
                    EnsureLatest(w, h);
                    _d3d.Context.CopySubresourceRegion(_latest!, 0, 0, 0, 0, texture, 0, new Box(0, 0, 0, w, h, 1));
                    _latestWidth = w;
                    _latestHeight = h;
                }
                Interlocked.Increment(ref _frameCount);
                Interlocked.Exchange(ref _lastFrameTicks, Environment.TickCount64);
            }

            if (resized && content.Width > 0 && content.Height > 0)
            {
                _poolSize = content;
                sender.Recreate(_d3d.WinRTDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
                Log.Info("Capture", $"Capture size changed to {content.Width}x{content.Height}");
            }
        }
        catch (Exception ex)
        {
            if (!_disposed) Log.Warn("Capture", $"FrameArrived failed: {ex.Message}");
        }
    }

    private void EnsureLatest(int w, int h)
    {
        if (_latest != null)
        {
            var d = _latest.Description;
            if (d.Width == w && d.Height == h) return;
            _latest.Dispose();
            _latest = null;
        }
        _latest = _d3d.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
    }

    /// <summary>Returns the most recent frame. Must be called while holding <see cref="D3DContext.Lock"/>.</summary>
    public bool TryGetLatest(out ID3D11Texture2D? texture, out int width, out int height)
    {
        texture = _latest;
        width = _latestWidth;
        height = _latestHeight;
        return texture != null && width > 0 && height > 0;
    }

    private static unsafe GraphicsCaptureItem CreateItem(IntPtr handle, bool monitor)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(Native.WindowsCreateString(cls, cls.Length, out IntPtr hstring));
        try
        {
            Guid iid = IID_IGraphicsCaptureItemInterop;
            Marshal.ThrowExceptionForHR(Native.RoGetActivationFactory(hstring, ref iid, out IntPtr factory));
            try
            {
                IntPtr* vtbl = *(IntPtr**)factory;
                Guid itemIid = IID_IGraphicsCaptureItem;
                IntPtr itemPtr;
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtbl[monitor ? 4 : 3];
                Marshal.ThrowExceptionForHR(fn(factory, handle, &itemIid, &itemPtr));
                try { return GraphicsCaptureItem.FromAbi(itemPtr); }
                finally { Marshal.Release(itemPtr); }
            }
            finally { Marshal.Release(factory); }
        }
        finally { Native.WindowsDeleteString(hstring); }
    }

    private static unsafe ID3D11Texture2D GetTexture(Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface surface)
    {
        IntPtr surfacePtr = ((WinRT.IWinRTObject)surface).NativeObject.ThisPtr;
        Guid iid = IID_IDirect3DDxgiInterfaceAccess;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surfacePtr, in iid, out IntPtr access));
        try
        {
            IntPtr* vtbl = *(IntPtr**)access;
            Guid texIid = IID_ID3D11Texture2D;
            IntPtr tex;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[3];
            Marshal.ThrowExceptionForHR(fn(access, &texIid, &tex));
            return new ID3D11Texture2D(tex);
        }
        finally { Marshal.Release(access); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _pool.FrameArrived -= OnFrameArrived; } catch { }
        try { _session.Dispose(); } catch { }
        try { _pool.Dispose(); } catch { }
        lock (_d3d.Lock)
        {
            _latest?.Dispose();
            _latest = null;
        }
        Log.Info("Capture", $"WGC stopped ({FramesArrived} frames received)");
    }
}
