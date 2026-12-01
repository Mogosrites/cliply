using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Cliply.Core.Capture;

/// <summary>Provides the most recent BGRA frame as a GPU texture.</summary>
public interface IFrameSource : IDisposable
{
    /// <summary>Called by the pacer before each frame (outside the device lock). Non-blocking.</summary>
    void Poll() { }

    /// <summary>Must be called while holding <see cref="D3DContext.Lock"/>.</summary>
    bool TryGetLatest(out ID3D11Texture2D? texture, out int width, out int height);
}

/// <summary>Adapter so WGC can be used as an <see cref="IFrameSource"/>.</summary>
public sealed class WgcFrameSource(WgcCaptureSource capture) : IFrameSource
{
    public WgcCaptureSource Capture { get; } = capture;
    public bool TryGetLatest(out ID3D11Texture2D? texture, out int width, out int height)
        => Capture.TryGetLatest(out texture, out width, out height);
    public void Dispose() => Capture.Dispose();
}

/// <summary>
/// Synthetic source for self-tests: four colored quadrants (red, green, blue, white)
/// plus a moving grey bar, so motion and color conversion can be verified after decoding.
/// </summary>
public sealed unsafe class TestPatternSource : IFrameSource
{
    private readonly D3DContext _d3d;
    private readonly ID3D11Texture2D _texture;
    private readonly byte[] _pixels;
    private readonly int _width, _height;
    private int _frame;

    public static readonly (byte R, byte G, byte B)[] QuadrantColors =
        [(220, 40, 40), (40, 200, 60), (40, 70, 220), (235, 235, 235)];

    public TestPatternSource(D3DContext d3d, int width, int height)
    {
        _d3d = d3d;
        _width = width;
        _height = height;
        _pixels = new byte[width * height * 4];
        _texture = d3d.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
    }

    /// <summary>Renders the next pattern frame into the texture (call before reading).</summary>
    public void Poll() => Advance();

    public void Advance()
    {
        int barX = (_frame * 16) % Math.Max(1, _width);
        int barW = Math.Max(8, _width / 40);
        fixed (byte* p = _pixels)
        {
            for (int y = 0; y < _height; y++)
            {
                byte* row = p + y * _width * 4;
                for (int x = 0; x < _width; x++)
                {
                    int q = (y < _height / 2 ? 0 : 2) + (x < _width / 2 ? 0 : 1);
                    var c = QuadrantColors[q];
                    bool bar = x >= barX && x < barX + barW && y > _height / 8 && y < _height / 8 + _height / 16;
                    row[x * 4 + 0] = bar ? (byte)128 : c.B;
                    row[x * 4 + 1] = bar ? (byte)128 : c.G;
                    row[x * 4 + 2] = bar ? (byte)128 : c.R;
                    row[x * 4 + 3] = 255;
                }
            }
            lock (_d3d.Lock)
            {
                _d3d.Context.UpdateSubresource(_texture, 0, null, (IntPtr)p, (uint)(_width * 4), 0);
            }
        }
        _frame++;
    }

    public bool TryGetLatest(out ID3D11Texture2D? texture, out int width, out int height)
    {
        texture = _texture;
        width = _width;
        height = _height;
        return true;
    }

    public void Dispose() => _texture.Dispose();
}
