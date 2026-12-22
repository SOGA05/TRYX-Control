using System.Runtime.InteropServices;

namespace TryxControl.Probe.Usb;

public sealed record UsbPrintDevice(string InterfacePath, string InstanceId);

/// <summary>Finds TRYX devices among the interfaces published by usbprint.sys.
/// Read-only: SetupAPI enumeration does not open or touch the device.</summary>
public static unsafe class DeviceLocator
{
    public const ushort TryxVendorId = 0x391A;
    public const ushort PanoramaProductId = 0x1011;

    public static IReadOnlyList<UsbPrintDevice> Find(ushort vendorId, ushort productId)
    {
        var result = new List<UsbPrintDevice>();
        var guid = Native.GuidDevInterfaceUsbPrint;
        IntPtr set = Native.SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero,
            Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
        if (set == new IntPtr(-1))
        {
            throw new InvalidOperationException($"SetupDiGetClassDevs failed, error {Marshal.GetLastWin32Error()}");
        }

        string needle = $"vid_{vendorId:x4}&pid_{productId:x4}";
        char* idBuffer = stackalloc char[512];
        try
        {
            for (uint index = 0; ; index++)
            {
                var ifData = new Native.SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<Native.SP_DEVICE_INTERFACE_DATA>() };
                if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref ifData))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == Native.ERROR_NO_MORE_ITEMS) break;
                    throw new InvalidOperationException($"SetupDiEnumDeviceInterfaces failed, error {error}");
                }

                var devInfo = new Native.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<Native.SP_DEVINFO_DATA>() };
                Native.SetupDiGetDeviceInterfaceDetailW(set, ref ifData, IntPtr.Zero, 0, out int required, ref devInfo);
                if (required <= 0) continue;

                IntPtr detail = Marshal.AllocHGlobal(required);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize: 8 on x64, 6 on x86.
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!Native.SetupDiGetDeviceInterfaceDetailW(set, ref ifData, detail, required, out _, ref devInfo))
                    {
                        continue;
                    }
                    string path = Marshal.PtrToStringUni(detail + 4) ?? string.Empty;
                    if (!path.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;

                    string instanceId = Native.SetupDiGetDeviceInstanceIdW(set, ref devInfo, idBuffer, 512, out _)
                        ? new string(idBuffer)
                        : "?";
                    result.Add(new UsbPrintDevice(path, instanceId));
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(set);
        }
        return result;
    }
}
