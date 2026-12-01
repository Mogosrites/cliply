using System.Runtime.InteropServices;
using Cliply.Core.Diagnostics;

namespace Cliply.Core.Audio;

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault, bool IsOutput)
{
    public override string ToString() => IsDefault ? $"{Name} (Standard)" : Name;
}

/// <summary>Enumerates active WASAPI endpoints and reports default-device changes.</summary>
public static class AudioDevices
{
    public static IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => Enumerate(EDataFlow.Render);
    public static IReadOnlyList<AudioDeviceInfo> GetInputDevices() => Enumerate(EDataFlow.Capture);

    private static List<AudioDeviceInfo> Enumerate(EDataFlow flow)
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            string? defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(flow, ERole.Console, out var def) == 0)
            {
                def.GetId(out defaultId);
                Marshal.ReleaseComObject(def);
            }
            if (enumerator.EnumAudioEndpoints(flow, WasapiConstants.DEVICE_STATE_ACTIVE, out var collection) != 0) return list;
            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) != 0) continue;
                device.GetId(out string id);
                list.Add(new AudioDeviceInfo(id, FriendlyName(device) ?? id, id == defaultId, flow == EDataFlow.Render));
                Marshal.ReleaseComObject(device);
            }
            Marshal.ReleaseComObject(collection);
            Marshal.ReleaseComObject(enumerator);
        }
        catch (Exception ex)
        {
            Log.Warn("Audio", $"Device enumeration failed: {ex.Message}");
        }
        return list.OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name).ToList();
    }

    internal static string? FriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(WasapiConstants.STGM_READ, out var store) != 0) return null;
        try
        {
            var key = WasapiConstants.PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out var pv) != 0) return null;
            try { return pv.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(pv.pointerValue) : null; }
            finally { WasapiConstants.PropVariantClear(ref pv); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }
}

/// <summary>COM callback for endpoint changes (default device switched, device removed …).</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class EndpointNotifier : IMMNotificationClient
{
    public event Action<EDataFlow, ERole>? DefaultChanged;
    public event Action<string>? DeviceRemoved;

    public int OnDeviceStateChanged(string deviceId, uint newState)
    {
        if (newState != WasapiConstants.DEVICE_STATE_ACTIVE) DeviceRemoved?.Invoke(deviceId);
        return 0;
    }
    public int OnDeviceAdded(string deviceId) => 0;
    public int OnDeviceRemoved(string deviceId) { DeviceRemoved?.Invoke(deviceId); return 0; }
    public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId) { DefaultChanged?.Invoke(flow, role); return 0; }
    public int OnPropertyValueChanged(string deviceId, PropertyKey key) => 0;
}
