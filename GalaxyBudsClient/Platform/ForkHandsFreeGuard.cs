using System;
#if Windows
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Serilog;
#endif

namespace GalaxyBudsClient.Platform;

/// <summary>
/// Fork (Windows only, see <see cref="ForkConfig.HandsFreeGuardEnabled"/>): makes sure the buds' microphone is there
/// after Connect.
///
/// The app only opens the SPP data channel. Windows brings the audio profiles up on its own once the link is up:
/// A2DP/stereo ("Headphones") and HFP/hands-free ("Headset", the microphone). Sometimes HFP doesn't come up and Windows
/// never retries, so the buds play audio but have no mic until they are reset in the case.
///
/// After every <see cref="BluetoothImpl.Connected"/> this waits for Windows to settle, finds the capture endpoint of
/// the buds (same ContainerId as the Bluetooth device, so it works with any name/language and with both the classic
/// and the Intel offload audio drivers), and if it is not active asks the Bluetooth audio driver to reconnect it with
/// KSPROPERTY_ONESHOT_RECONNECT. That is the call behind "Connect" in the Windows sound settings; it needs no admin.
/// An endpoint the user disabled is left alone.
/// </summary>
public static class ForkHandsFreeGuard
{
    public static void Init()
    {
#if Windows
        if (ForkConfig.HandsFreeGuardEnabled)
            BluetoothImpl.Instance.Connected += OnConnected;
#endif
    }

#if Windows
    /// <summary>Time for Windows to bring the audio profiles up by itself before we look.</summary>
    private const int SettleDelayMs = 8000;
    private const int ReconnectAttempts = 2;
    private const int ReconnectSettleMs = 6000;

    private static int _running;

    private static void OnConnected(object? sender, EventArgs e)
    {
        var mac = BluetoothImpl.Instance.Device.Current?.MacAddress;
        if (string.IsNullOrEmpty(mac))
            return;
        // A second Connected (e.g. MultipointPatcher's restore) while a check runs is covered by that check
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;

        // Thread pool threads are MTA, which the audio COM interfaces need (IKsControl has no cross-apartment proxy)
        Task.Run(async () =>
        {
            try
            {
                await CheckAsync(mac);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "ForkHandsFreeGuard: Check failed");
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        });
    }

    private static async Task CheckAsync(string mac)
    {
        await Task.Delay(SettleDelayMs);
        if (!StillConnectedTo(mac))
            return;

        var container = await GetContainerIdAsync(mac);
        if (container == null)
        {
            Log.Warning("ForkHandsFreeGuard: No ContainerId for {Mac}, skipping", mac);
            return;
        }

        for (var attempt = 0; ; attempt++)
        {
            var endpoints = Audio.FindCaptureEndpoints(container.Value);
            if (endpoints.Count == 0)
            {
                Log.Information("ForkHandsFreeGuard: No usable hands-free endpoint (HFP disabled?), skipping");
                return;
            }

            var active = endpoints.Find(x => x.State == Audio.DeviceStateActive);
            if (active != null)
            {
                if (attempt == 0)
                    Log.Debug("ForkHandsFreeGuard: Microphone '{Name}' active", active.Name);
                else
                    Log.Information("ForkHandsFreeGuard: Microphone '{Name}' active after {N} reconnect(s)", active.Name, attempt);
                return;
            }

            if (attempt >= ReconnectAttempts)
            {
                Log.Warning("ForkHandsFreeGuard: Microphone still missing after {N} reconnect(s)", attempt);
                return;
            }
            if (!StillConnectedTo(mac))
                return;

            var target = endpoints.Find(x => x.FilterId != null);
            if (target == null)
            {
                Log.Warning("ForkHandsFreeGuard: Microphone missing and no driver filter to reconnect it");
                return;
            }

            Log.Information("ForkHandsFreeGuard: Microphone '{Name}' missing (state {State}), reconnecting hands-free",
                target.Name, target.State);
            var hr = Audio.OneShotReconnect(target.FilterId!);
            if (hr != 0)
            {
                Log.Warning("ForkHandsFreeGuard: ONESHOT_RECONNECT failed, HRESULT 0x{Hr:X8}", hr);
                return;
            }

            await Task.Delay(ReconnectSettleMs);
        }
    }

    private static bool StillConnectedTo(string mac) =>
        BluetoothImpl.Instance.IsConnected &&
        string.Equals(BluetoothImpl.Instance.Device.Current?.MacAddress, mac, StringComparison.OrdinalIgnoreCase);

    private static async Task<Guid?> GetContainerIdAsync(string mac)
    {
        var address = Convert.ToUInt64(mac.Replace(":", "").Replace("-", ""), 16);
        using var device = await BluetoothDevice.FromBluetoothAddressAsync(address);
        if (device == null)
            return null;

        const string key = "System.Devices.Aep.ContainerId";
        var info = await DeviceInformation.CreateFromIdAsync(device.DeviceId, [key],
            DeviceInformationKind.AssociationEndpoint);
        return info.Properties.TryGetValue(key, out var value) && value is Guid guid ? guid : null;
    }

    /// <summary>Minimal Core Audio / KS interop.</summary>
    private static class Audio
    {
        public const int DeviceStateActive = 1;
        private const int DeviceStateNotPresent = 4;
        private const int DeviceStateUnplugged = 8;
        private const int DataFlowCapture = 1;
        private const int ClsctxAll = 0x17;

        private static readonly Guid IidDeviceTopology = new("2A07407E-6497-4A18-9787-32F79BD0D98F");
        private static readonly Guid IidKsControl = new("28F54685-06FD-11D2-B27A-00A0C9223196");
        private static readonly Guid KsPropSetIdBtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
        private const int KsPropertyOneShotReconnect = 0;
        private const int KsPropertyTypeGet = 1;

        private static PropertyKey _pkeyFriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
        private static PropertyKey _pkeyContainerId = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

        public sealed record Endpoint(string Name, int State, string? FilterId);

        /// <summary>Capture endpoints of the given container that are active, not present or unplugged (not disabled).</summary>
        public static List<Endpoint> FindCaptureEndpoints(Guid container)
        {
            var result = new List<Endpoint>();
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            Check(enumerator.EnumAudioEndpoints(DataFlowCapture,
                DeviceStateActive | DeviceStateNotPresent | DeviceStateUnplugged, out var collection));
            Check(collection.GetCount(out var count));
            for (var i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) != 0)
                    continue;
                if (device.OpenPropertyStore(0, out var store) != 0)
                    continue;
                if (ReadGuid(store, ref _pkeyContainerId) != container)
                    continue;
                device.GetState(out var state);
                result.Add(new Endpoint(ReadString(store, ref _pkeyFriendlyName) ?? "?", state, GetFilterId(device)));
            }
            return result;
        }

        /// <summary>KSPROPERTY_ONESHOT_RECONNECT on the endpoint's KS filter; returns the HRESULT.</summary>
        public static int OneShotReconnect(string filterId)
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            var hr = enumerator.GetDevice(filterId, out var filter);
            if (hr != 0)
                return hr;
            var iid = IidKsControl;
            hr = filter.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var obj);
            if (hr != 0)
                return hr;
            var property = new KsProperty { Set = KsPropSetIdBtAudio, Id = KsPropertyOneShotReconnect, Flags = KsPropertyTypeGet };
            return ((IKsControl)obj).KsProperty(ref property, Marshal.SizeOf<KsProperty>(), IntPtr.Zero, 0, out _);
        }

        private static string? GetFilterId(IMMDevice device)
        {
            var iid = IidDeviceTopology;
            if (device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var obj) != 0)
                return null;
            if (((IDeviceTopology)obj).GetConnector(0, out var connector) != 0)
                return null;
            return connector.GetDeviceIdConnectedTo(out var id) == 0 ? id : null;
        }

        private static Guid? ReadGuid(IPropertyStore store, ref PropertyKey key)
        {
            if (store.GetValue(ref key, out var value) != 0)
                return null;
            try
            {
                return value.vt == 72 /* VT_CLSID */ ? Marshal.PtrToStructure<Guid>(value.pointer) : null;
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }

        private static string? ReadString(IPropertyStore store, ref PropertyKey key)
        {
            if (store.GetValue(ref key, out var value) != 0)
                return null;
            try
            {
                return value.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(value.pointer) : null;
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }

        private static void Check(int hr)
        {
            if (hr != 0)
                Marshal.ThrowExceptionForHR(hr);
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant value);

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey(Guid fmtid, int pid)
        {
            public Guid fmtid = fmtid;
            public int pid = pid;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public short vt;
            [FieldOffset(8)] public IntPtr pointer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KsProperty
        {
            public Guid Set;
            public int Id;
            public int Flags;
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator;

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int Item(int index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                [MarshalAs(UnmanagedType.IUnknown)] out object instance);
            [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out int state);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetAt(int index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDeviceTopology
        {
            [PreserveSig] int GetConnectorCount(out int count);
            [PreserveSig] int GetConnector(int index, out IConnector connector);
        }

        [ComImport, Guid("9c2c4058-23f5-41de-877a-df3af236a09e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IConnector
        {
            [PreserveSig] int GetConnectorType(out int type); // IConnector::GetType (vtable order is what matters)
            [PreserveSig] int GetDataFlow(out int flow);
            [PreserveSig] int ConnectTo(IConnector other);
            [PreserveSig] int Disconnect();
            [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
            [PreserveSig] int GetConnectedTo(out IConnector other);
            [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IKsControl
        {
            [PreserveSig] int KsProperty(ref KsProperty property, int propertyLength, IntPtr data, int dataLength,
                out int bytesReturned);
        }
    }
#endif
}
