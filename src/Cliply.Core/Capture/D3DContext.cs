using System.Runtime.InteropServices;
using Cliply.Core.Diagnostics;
using Cliply.Core.Interop;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.DirectX.Direct3D11;

namespace Cliply.Core.Capture;

public enum GpuVendor { Unknown, AMD, NVIDIA, Intel, Microsoft, Qualcomm }

public sealed record GpuAdapterInfo(
    int Index, string Name, GpuVendor Vendor, uint VendorId, uint DeviceId, long Luid,
    ulong DedicatedVideoMemory, bool IsSoftware)
{
    public static GpuVendor VendorFromId(uint id) => id switch
    {
        0x1002 or 0x1022 => GpuVendor.AMD,
        0x10DE => GpuVendor.NVIDIA,
        0x8086 => GpuVendor.Intel,
        0x1414 => GpuVendor.Microsoft,
        0x5143 or 0x4D4F4351 => GpuVendor.Qualcomm,
        _ => GpuVendor.Unknown,
    };

    public override string ToString() => $"{Name} ({Vendor}, {DedicatedVideoMemory / (1024 * 1024)} MB)";
}

/// <summary>
/// A Direct3D 11 device (with video support) plus its WinRT wrapper for Windows Graphics Capture.
/// The immediate context is multithread-protected; multi-call sequences must take <see cref="Lock"/>.
/// </summary>
public sealed class D3DContext : IDisposable
{
    public GpuAdapterInfo Adapter { get; }
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public ID3D11VideoDevice? VideoDevice { get; }
    public ID3D11VideoContext? VideoContext { get; }
    public ID3D11VideoContext1? VideoContext1 { get; }
    public IDirect3DDevice WinRTDevice { get; }
    public FeatureLevel FeatureLevel { get; }
    public object Lock { get; } = new();

    private D3DContext(GpuAdapterInfo adapter, ID3D11Device device, ID3D11DeviceContext context, FeatureLevel level)
    {
        Adapter = adapter;
        Device = device;
        Context = context;
        FeatureLevel = level;

        using (var mt = context.QueryInterfaceOrNull<ID3D11Multithread>())
        {
            mt?.SetMultithreadProtected(true);
        }

        VideoDevice = device.QueryInterfaceOrNull<ID3D11VideoDevice>();
        VideoContext = context.QueryInterfaceOrNull<ID3D11VideoContext>();
        VideoContext1 = context.QueryInterfaceOrNull<ID3D11VideoContext1>();

        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        try { dxgiDevice.SetGPUThreadPriority(7); } catch { /* requires privileges on some systems */ }
        int hr = Native.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out IntPtr inspectable);
        Marshal.ThrowExceptionForHR(hr);
        try { WinRTDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
        finally { Marshal.Release(inspectable); }
    }

    public bool HasVideoProcessor => VideoDevice != null && VideoContext != null;

    /// <summary>Returns the current device-removed reason (S_OK = healthy).</summary>
    public int DeviceRemovedReason
    {
        get { try { return Device.DeviceRemovedReason.Code; } catch { return unchecked((int)0x887A0005); } }
    }

    public static IReadOnlyList<GpuAdapterInfo> EnumerateAdapters()
    {
        var list = new List<GpuAdapterInfo>();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1? adapter).Success; i++)
        {
            using (adapter)
            {
                var d = adapter!.Description1;
                bool software = (d.Flags & AdapterFlags.Software) != 0 || d.VendorId == 0x1414 && d.DeviceId == 0x8c;
                list.Add(new GpuAdapterInfo((int)i, d.Description.Trim(), GpuAdapterInfo.VendorFromId(d.VendorId), d.VendorId, d.DeviceId,
                    LuidToLong(d.Luid), (ulong)d.DedicatedVideoMemory, software));
            }
        }
        return list;
    }

    /// <summary>Finds the adapter that drives the given monitor (HMONITOR).</summary>
    public static GpuAdapterInfo? FindAdapterForMonitor(IntPtr hmonitor)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1? adapter).Success; i++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter!.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                {
                    using (output)
                    {
                        if (output!.Description.Monitor == hmonitor)
                        {
                            var d = adapter.Description1;
                            return new GpuAdapterInfo((int)i, d.Description.Trim(), GpuAdapterInfo.VendorFromId(d.VendorId), d.VendorId, d.DeviceId,
                                LuidToLong(d.Luid), (ulong)d.DedicatedVideoMemory, (d.Flags & AdapterFlags.Software) != 0);
                        }
                    }
                }
            }
        }
        return null;
    }

    public static D3DContext Create(GpuAdapterInfo? preferred)
    {
        var adapters = EnumerateAdapters();
        GpuAdapterInfo? target = preferred != null ? adapters.FirstOrDefault(a => a.Luid == preferred.Luid) : null;
        target ??= adapters.Where(a => !a.IsSoftware).OrderByDescending(a => a.DedicatedVideoMemory).FirstOrDefault();
        if (target == null) throw new InvalidOperationException("Keine Grafikkarte (DXGI-Adapter) gefunden.");

        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        factory.EnumAdapters1((uint)target.Index, out IDXGIAdapter1? adapter).CheckError();
        using (adapter)
        {
            FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
            var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
            var result = D3D11.D3D11CreateDevice(adapter!, DriverType.Unknown, flags, levels,
                out ID3D11Device? device, out FeatureLevel level, out ID3D11DeviceContext? context);
            if (result.Failure)
            {
                Log.Warn("D3D", $"Device creation with video support failed ({result}); retrying without video support.");
                flags = DeviceCreationFlags.BgraSupport;
                D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, flags, levels, out device, out level, out context).CheckError();
            }
            var ctx = new D3DContext(target, device!, context!, level);
            Log.Info("D3D", $"Device created on {target} (feature level {level}, video processor: {ctx.HasVideoProcessor})");
            return ctx;
        }
    }

    internal static long LuidToLong(Luid luid) => ((long)luid.HighPart << 32) | luid.LowPart;

    public void Dispose()
    {
        try { (WinRTDevice as IDisposable)?.Dispose(); } catch { }
        VideoContext1?.Dispose();
        VideoContext?.Dispose();
        VideoDevice?.Dispose();
        try { Context.ClearState(); Context.Flush(); } catch { }
        Context.Dispose();
        Device.Dispose();
    }
}
