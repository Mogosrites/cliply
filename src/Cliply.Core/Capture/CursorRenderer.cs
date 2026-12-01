using System.Runtime.InteropServices;
using System.Text;
using Cliply.Core.Diagnostics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Cliply.Core.Capture;

/// <summary>
/// Draws the mouse pointer onto a BGRA texture with alpha blending (Desktop Duplication delivers
/// the desktop without the pointer). Shaders are compiled at runtime with the system's
/// d3dcompiler_47.dll, so no extra dependency is needed.
/// All calls must be made while holding <see cref="D3DContext.Lock"/>.
/// </summary>
internal sealed unsafe class CursorRenderer : IDisposable
{
    private const string Hlsl = """
        Texture2D tex : register(t0);
        SamplerState smp : register(s0);
        struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        VSOut VS(uint id : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.uv = uv;
            o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }
        float4 PS(VSOut i) : SV_Target { return tex.Sample(smp, i.uv); }
        """;

    private readonly D3DContext _d3d;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11BlendState _blend;
    private readonly ID3D11SamplerState _sampler;
    private ID3D11Texture2D? _cursorTexture;
    private ID3D11ShaderResourceView? _cursorView;
    private ID3D11RenderTargetView? _targetView;
    private IntPtr _targetViewTexture;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool HasShape => _cursorView != null;

    public CursorRenderer(D3DContext d3d)
    {
        _d3d = d3d;
        _vs = d3d.Device.CreateVertexShader(Compile("VS", "vs_4_0"));
        _ps = d3d.Device.CreatePixelShader(Compile("PS", "ps_4_0"));
        _blend = d3d.Device.CreateBlendState(BlendDescription.AlphaBlend); // premultiplied alpha
        _sampler = d3d.Device.CreateSamplerState(SamplerDescription.PointClamp);
    }

    /// <summary>Builds the cursor texture from a DXGI pointer shape buffer.</summary>
    public void SetShape(byte[] buffer, OutduplPointerShapeInfo info)
    {
        int w = (int)info.Width;
        int type = (int)info.Type;
        int h = type == 1 ? (int)info.Height / 2 : (int)info.Height; // monochrome: AND + XOR mask stacked
        int pitch = (int)info.Pitch;
        if (w <= 0 || h <= 0) return;
        var pixels = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                byte b, g, r, a;
                if (type == 1)
                {
                    int bit = 0x80 >> (x % 8);
                    bool and = (buffer[y * pitch + x / 8] & bit) != 0;
                    bool xor = (buffer[(y + h) * pitch + x / 8] & bit) != 0;
                    if (and && !xor) { b = g = r = a = 0; }                 // transparent
                    else if (!and && !xor) { b = g = r = 0; a = 255; }      // black
                    else if (!and && xor) { b = g = r = 255; a = 255; }     // white
                    else { b = g = r = 128; a = 255; }                       // inverted → visible grey
                }
                else
                {
                    int s = y * pitch + x * 4;
                    b = buffer[s]; g = buffer[s + 1]; r = buffer[s + 2]; a = buffer[s + 3];
                    if (type == 4) // masked color: alpha 0 = opaque color, 0xFF = XOR
                    {
                        if (a == 0) a = 255;
                        else { a = (byte)(b | g | r) == 0 ? (byte)0 : (byte)255; if (a != 0) { b = g = r = 128; } }
                    }
                    // premultiply
                    b = (byte)(b * a / 255); g = (byte)(g * a / 255); r = (byte)(r * a / 255);
                }
                pixels[o] = b; pixels[o + 1] = g; pixels[o + 2] = r; pixels[o + 3] = a;
            }
        }

        _cursorView?.Dispose();
        _cursorTexture?.Dispose();
        fixed (byte* p = pixels)
        {
            _cursorTexture = _d3d.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
            }, new SubresourceData(p, (uint)(w * 4)));
        }
        _cursorView = _d3d.Device.CreateShaderResourceView(_cursorTexture);
        Width = w;
        Height = h;
    }

    public void Draw(ID3D11Texture2D target, int x, int y)
    {
        if (_cursorView == null) return;
        if (_targetView == null || _targetViewTexture != target.NativePointer)
        {
            _targetView?.Dispose();
            _targetView = _d3d.Device.CreateRenderTargetView(target);
            _targetViewTexture = target.NativePointer;
        }
        var ctx = _d3d.Context;
        ctx.OMSetRenderTargets(_targetView);
        ctx.RSSetViewport(new Viewport(x, y, Width, Height));
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.IASetInputLayout(null);
        ctx.VSSetShader(_vs);
        ctx.PSSetShader(_ps);
        ctx.PSSetShaderResource(0, _cursorView);
        ctx.PSSetSampler(0, _sampler);
        ctx.OMSetBlendState(_blend);
        ctx.Draw(3, 0);
        ctx.OMSetRenderTargets((ID3D11RenderTargetView?)null);
        ctx.PSSetShaderResource(0, null!);
    }

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte[] src, nuint size, string? name, IntPtr defines, IntPtr include,
        string entry, string target, uint flags1, uint flags2, out IntPtr code, out IntPtr errors);

    private static byte[] Compile(string entry, string profile)
    {
        var src = Encoding.ASCII.GetBytes(Hlsl);
        int hr = D3DCompile(src, (nuint)src.Length, "cursor", IntPtr.Zero, IntPtr.Zero, entry, profile, 1 << 15 /* OPTIMIZATION_LEVEL3 */, 0, out IntPtr code, out IntPtr errors);
        try
        {
            if (hr < 0)
            {
                string msg = errors != IntPtr.Zero ? Marshal.PtrToStringAnsi(BlobPointer(errors), (int)BlobSize(errors)) : $"0x{hr:X8}";
                throw new InvalidOperationException($"Shader-Kompilierung fehlgeschlagen: {msg}");
            }
            var bytes = new byte[(int)BlobSize(code)];
            Marshal.Copy(BlobPointer(code), bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            if (code != IntPtr.Zero) Marshal.Release(code);
            if (errors != IntPtr.Zero) Marshal.Release(errors);
        }
    }

    private static IntPtr BlobPointer(IntPtr blob) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)(*(IntPtr**)blob)[3])(blob);
    private static nuint BlobSize(IntPtr blob) => ((delegate* unmanaged[Stdcall]<IntPtr, nuint>)(*(IntPtr**)blob)[4])(blob);

    public void Dispose()
    {
        _targetView?.Dispose();
        _cursorView?.Dispose();
        _cursorTexture?.Dispose();
        _sampler.Dispose();
        _blend.Dispose();
        _ps.Dispose();
        _vs.Dispose();
    }
}
