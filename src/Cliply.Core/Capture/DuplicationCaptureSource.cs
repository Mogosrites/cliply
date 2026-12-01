using Cliply.Core.Diagnostics;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Cliply.Core.Capture;

/// <summary>
/// Monitor capture via DXGI Desktop Duplication. Unlike Windows Graphics Capture it never shows a
/// yellow capture border and works on Windows 10 and 11 alike.
///
/// The duplication is polled non-blocking (timeout 0) from the encoder's pacer thread right
/// before each frame: AcquireNextFrame holds the device lock while it waits, so a blocking
/// capture thread would stall every other D3D call. Polling also means only frames that are
/// actually encoded get copied.
///
/// The desktop image is copied into a clean "desktop" texture; the pointer is composited into the
/// "latest" texture the converter reads. Access loss (UAC prompt, lock screen, mode change,
/// exclusive fullscreen switch) is handled by re-creating the duplication with back-off.
/// </summary>
public sealed class DuplicationCaptureSource : IFrameSource
{
    private const int WaitTimeout = unchecked((int)0x887A0027);
    private const int AccessLost = unchecked((int)0x887A0026);

    private readonly D3DContext _d3d;
    private readonly IntPtr _monitor;
    private readonly bool _captureCursor;
    private IDXGIOutputDuplication? _duplication;
    private const int PatchSize = 512;
    private ID3D11Texture2D? _latest;    // desktop + pointer (read by the converter)
    private ID3D11Texture2D? _patch;     // pixels under the pointer, to undo it on pointer-only updates
    private int _patchX, _patchY, _patchW, _patchH;
    private bool _patchValid;
    private int _width, _height;
    private readonly CursorRenderer? _cursor;
    private bool _pointerVisible;
    private int _pointerX, _pointerY;
    private byte[] _shapeBuffer = new byte[64 * 64 * 4];
    private long _frameCount;
    private long _lastFrameTicks;
    private long _nextRetryTicks;
    private int _failures;
    private bool _disposed;

    public CaptureTarget Target { get; }
    public long FramesArrived => Interlocked.Read(ref _frameCount);
    public long LastFrameTicks => Interlocked.Read(ref _lastFrameTicks);
    public int Width => _width;
    public int Height => _height;
    /// <summary>True while the duplication is lost and being re-established.</summary>
    public bool IsInterrupted => _duplication == null;
    public string? LastError { get; private set; }

    public DuplicationCaptureSource(D3DContext d3d, CaptureTarget target, bool captureCursor, int fallbackWidth = 0, int fallbackHeight = 0)
    {
        _d3d = d3d;
        Target = target;
        _monitor = target.Handle;
        _captureCursor = captureCursor;
        try
        {
            CreateDuplication(throwOnError: true);
        }
        catch (SharpGen.Runtime.SharpGenException ex) when (ex.HResult == unchecked((int)0x80070005) && fallbackWidth > 0)
        {
            // Secure desktop (lock screen, UAC prompt): keep Desktop Duplication and start as soon as it is available.
            Log.Info("Capture", "Desktop is locked or a secure desktop is active – capture starts automatically when it becomes available.");
            _width = fallbackWidth;
            _height = fallbackHeight;
            _nextRetryTicks = Environment.TickCount64 + 500;
        }
        if (captureCursor)
        {
            try { _cursor = new CursorRenderer(d3d); }
            catch (Exception ex) { Log.Warn("Capture", $"Pointer rendering unavailable: {ex.Message}"); }
        }
        Log.Info("Capture", $"Desktop Duplication started: {target.Description} ({_width}x{_height}), cursor={captureCursor}");
    }

    private void CreateDuplication(bool throwOnError)
    {
        try { _duplication?.Dispose(); } catch { }
        _duplication = null;
        try
        {
            using var dxgiDevice = _d3d.Device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            IDXGIOutput? output = null;
            for (uint i = 0; adapter.EnumOutputs(i, out IDXGIOutput? o).Success; i++)
            {
                if (o!.Description.Monitor == _monitor) { output = o; break; }
                o.Dispose();
            }
            if (output == null)
                throw new NotSupportedException("Der Monitor hängt nicht an der Grafikkarte des Aufnahmegeräts (Desktop Duplication nicht möglich).");
            using (output)
            using (var output1 = output.QueryInterface<IDXGIOutput1>())
            {
                _duplication = output1.DuplicateOutput(_d3d.Device);
            }
            var desc = _duplication.Description;
            _width = (int)desc.ModeDescription.Width;
            _height = (int)desc.ModeDescription.Height;
            if (desc.Rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270)
                Log.Warn("Capture", "Rotated (portrait) monitor: image will be recorded unrotated.");
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            if (throwOnError) throw;
        }
    }

    /// <summary>Fetches the newest desktop image if one is available (non-blocking). Pacer thread only.</summary>
    public void Poll()
    {
        if (_disposed) return;
        if (_duplication == null)
        {
            if (Environment.TickCount64 < _nextRetryTicks) return;
            CreateDuplication(throwOnError: false);
            if (_duplication == null)
            {
                _failures++;
                _nextRetryTicks = Environment.TickCount64 + Math.Min(2000, 100 * _failures);
                if (_failures % 10 == 1) Log.Warn("Capture", $"Desktop Duplication unavailable: {LastError}");
                return;
            }
            if (_failures > 0) Log.Info("Capture", $"Desktop Duplication re-established after {_failures} attempts.");
            _failures = 0;
        }

        IDXGIResource? resource = null;
        try
        {
            var result = _duplication.AcquireNextFrame(0, out OutduplFrameInfo info, out resource);
            if (result.Code == WaitTimeout) return;
            if (result.Failure)
            {
                if (result.Code != AccessLost) Log.Info("Capture", $"AcquireNextFrame: 0x{result.Code:X8}");
                try { _duplication.Dispose(); } catch { }
                _duplication = null;
                _nextRetryTicks = Environment.TickCount64 + 50;
                return;
            }
            try { ProcessFrame(info, resource!); }
            finally { _duplication.ReleaseFrame(); }
        }
        catch (Exception ex)
        {
            Log.Warn("Capture", $"Duplication frame failed: {ex.Message}");
            try { _duplication?.Dispose(); } catch { }
            _duplication = null;
        }
        finally { resource?.Dispose(); }
    }

    private void ProcessFrame(OutduplFrameInfo info, IDXGIResource resource)
    {
        bool desktopUpdated = info.LastPresentTime != 0 || info.AccumulatedFrames > 0 || _latest == null;
        bool pointerUpdated = false;

        if (_captureCursor && info.LastMouseUpdateTime != 0)
        {
            pointerUpdated = true;
            _pointerVisible = info.PointerPosition.Visible;
            _pointerX = info.PointerPosition.Position.X;
            _pointerY = info.PointerPosition.Position.Y;
        }
        if (_captureCursor && info.PointerShapeBufferSize > 0) { UpdatePointerShape(info.PointerShapeBufferSize); pointerUpdated = true; }
        if (!desktopUpdated && !pointerUpdated) return;

        lock (_d3d.Lock)
        {
            if (desktopUpdated)
            {
                // One full copy per new desktop image; the pointer is drawn on top afterwards.
                using var tex = resource.QueryInterface<ID3D11Texture2D>();
                var d = tex.Description;
                EnsureTextures((int)d.Width, (int)d.Height);
                _d3d.Context.CopyResource(_latest!, tex);
                _patchValid = false;
            }
            else if (_latest == null) return;
            else RestorePatch(); // pointer moved: put back the pixels under the old pointer position

            if (_captureCursor && _pointerVisible && _cursor is { HasShape: true })
            {
                SavePatch(_pointerX, _pointerY, _cursor.Width, _cursor.Height);
                _cursor.Draw(_latest!, _pointerX, _pointerY);
            }
        }
        Interlocked.Increment(ref _frameCount);
        Interlocked.Exchange(ref _lastFrameTicks, Environment.TickCount64);
    }

    private void SavePatch(int px, int py, int cw, int ch)
    {
        int x0 = Math.Max(0, px), y0 = Math.Max(0, py);
        int x1 = Math.Min(_width, Math.Min(px + cw, x0 + PatchSize)), y1 = Math.Min(_height, Math.Min(py + ch, y0 + PatchSize));
        if (x1 <= x0 || y1 <= y0) { _patchValid = false; return; }
        _patch ??= _d3d.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = PatchSize, Height = PatchSize, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
        });
        _d3d.Context.CopySubresourceRegion(_patch, 0, 0, 0, 0, _latest!, 0, new Vortice.Mathematics.Box(x0, y0, 0, x1, y1, 1));
        _patchX = x0; _patchY = y0; _patchW = x1 - x0; _patchH = y1 - y0;
        _patchValid = true;
    }

    private void RestorePatch()
    {
        if (!_patchValid || _patch == null) return;
        _d3d.Context.CopySubresourceRegion(_latest!, 0, (uint)_patchX, (uint)_patchY, 0, _patch, 0,
            new Vortice.Mathematics.Box(0, 0, 0, _patchW, _patchH, 1));
        _patchValid = false;
    }

    private unsafe void UpdatePointerShape(uint size)
    {
        if (_shapeBuffer.Length < size) _shapeBuffer = new byte[size];
        fixed (byte* p = _shapeBuffer)
        {
            var r = _duplication!.GetFramePointerShape(size, (IntPtr)p, out _, out OutduplPointerShapeInfo shape);
            if (r.Failure || _cursor == null) return;
            lock (_d3d.Lock)
            {
                try { _cursor.SetShape(_shapeBuffer, shape); }
                catch (Exception ex) { Log.Debug("Capture", $"Pointer shape: {ex.Message}"); }
            }
        }
    }

    private void EnsureTextures(int w, int h)
    {
        if (_latest != null && _latest.Description.Width == w && _latest.Description.Height == h) return;
        _latest?.Dispose();
        _latest = _d3d.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        _patchValid = false;
        _width = w;
        _height = h;
    }

    public bool TryGetLatest(out ID3D11Texture2D? texture, out int width, out int height)
    {
        texture = _latest;
        width = _width;
        height = _height;
        return texture != null && width > 0 && height > 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _duplication?.Dispose(); } catch { }
        _duplication = null;
        lock (_d3d.Lock)
        {
            _cursor?.Dispose();
            _patch?.Dispose();
            _latest?.Dispose();
            _latest = _patch = null;
        }
        Log.Info("Capture", $"Desktop Duplication stopped ({FramesArrived} frames)");
    }
}
