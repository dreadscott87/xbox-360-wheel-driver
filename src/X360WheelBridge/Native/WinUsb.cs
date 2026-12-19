using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace X360WheelBridge.Native;

/// <summary>
/// Minimal SetupAPI + WinUSB binding: enough to enumerate USB devices, open
/// the Xbox 360 wireless receiver, and move interrupt packets in both
/// directions. Only used by the raw backend, which needs the receiver bound to
/// WinUSB rather than to the in-box xusb22 driver, with a device interface
/// GUID registered (see <see cref="BridgeInterfaceGuid"/>).
/// </summary>
internal static class WinUsb
{
    /// <summary>
    /// The project's WinUSB device interface GUID. In-box winusb.inf registers
    /// no interface of its own: WinUSB only exposes one when the device's
    /// <c>Device Parameters\DeviceInterfaceGUIDs</c> value names a GUID.
    /// tools/bind-clone-receiver.ps1 -Driver WinUSB writes this one.
    /// </summary>
    public static readonly Guid BridgeInterfaceGuid =
        new("7E1C4F2A-3B60-4E5D-9A21-5C0F1B8D2E47");

    /// <summary>
    /// GUID_DEVINTERFACE_USB_DEVICE: registered by the USB hub for every USB
    /// device, whatever function driver is loaded on top. It belongs to the
    /// hub's PDO, so WinUsb_Initialize on it fails (ERROR_INVALID_HANDLE).
    /// Used only to see which devices are plugged in, never to open one.
    /// </summary>
    public static readonly Guid UsbDeviceInterface =
        new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    private const int DIGCF_PRESENT = 0x02;
    private const int DIGCF_DEVICEINTERFACE = 0x10;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;
    private const int ERROR_NO_MORE_ITEMS = 259;

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SP_DEVICE_INTERFACE_DETAIL_DATA
    {
        public int cbSize;
        // Followed by a variable-length DevicePath; read manually from the buffer.
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct USB_INTERFACE_DESCRIPTOR
    {
        public byte bLength;
        public byte bDescriptorType;
        public byte bInterfaceNumber;
        public byte bAlternateSetting;
        public byte bNumEndpoints;
        public byte bInterfaceClass;
        public byte bInterfaceSubClass;
        public byte bInterfaceProtocol;
        public byte iInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WINUSB_PIPE_INFORMATION
    {
        public int PipeType;      // 0 control, 1 isochronous, 2 bulk, 3 interrupt
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    internal const int UsbdPipeTypeInterrupt = 3;

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, int flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
        ref Guid interfaceClassGuid, int memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData,
        int deviceInterfaceDetailDataSize, out int requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Initialize(SafeFileHandle deviceHandle, out IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Free(IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_GetAssociatedInterface(IntPtr interfaceHandle, byte associatedInterfaceIndex,
        out IntPtr associatedInterfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryInterfaceSettings(IntPtr interfaceHandle, byte alternateSettingNumber,
        out USB_INTERFACE_DESCRIPTOR descriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryPipe(IntPtr interfaceHandle, byte alternateSettingNumber,
        byte pipeIndex, out WINUSB_PIPE_INFORMATION pipeInformation);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ReadPipe(IntPtr interfaceHandle, byte pipeId, byte[] buffer,
        int bufferLength, out int lengthTransferred, IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_WritePipe(IntPtr interfaceHandle, byte pipeId, byte[] buffer,
        int bufferLength, out int lengthTransferred, IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_SetPipePolicy(IntPtr interfaceHandle, byte pipeId, uint policyType,
        int valueLength, ref uint value);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_AbortPipe(IntPtr interfaceHandle, byte pipeId);

    private const uint PIPE_TRANSFER_TIMEOUT = 0x03;
    private const uint RAW_IO = 0x07;

    /// <summary>Paths of every present device interface of class <paramref name="interfaceGuid"/>.</summary>
    public static IEnumerable<string> EnumerateInterfacePaths(Guid interfaceGuid)
    {
        var guid = interfaceGuid;
        IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero,
            DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
            yield break;

        try
        {
            for (int index = 0; ; index++)
            {
                var ifaceData = new SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>(),
                };

                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref ifaceData))
                {
                    if (Marshal.GetLastWin32Error() == ERROR_NO_MORE_ITEMS)
                        yield break;
                    yield break;
                }

                SetupDiGetDeviceInterfaceDetail(set, ref ifaceData, IntPtr.Zero, 0, out int required, IntPtr.Zero);
                if (required <= 0)
                    continue;

                IntPtr buffer = Marshal.AllocHGlobal(required);
                try
                {
                    // cbSize is the size of the fixed part of the struct: 8 on
                    // x64 (int + first WCHAR, padded), not the buffer size.
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref ifaceData, buffer, required, out _, IntPtr.Zero))
                        continue;

                    string? path = Marshal.PtrToStringUni(buffer + 4);
                    if (!string.IsNullOrEmpty(path))
                        yield return path;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    public static SafeFileHandle Open(string devicePath)
        => CreateFile(devicePath, GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OVERLAPPED, IntPtr.Zero);

    public static bool Initialize(SafeFileHandle device, out IntPtr handle)
        => WinUsb_Initialize(device, out handle);

    /// <summary>
    /// Turns a device interface path (<c>\\?\usb#vid_045e&amp;pid_0291#6&amp;2f98...#{guid}</c>)
    /// into its device instance ID (<c>USB\VID_045E&amp;PID_0291\6&amp;2F98...</c>).
    /// </summary>
    public static string? InstanceIdFromPath(string path)
    {
        string p = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        int guidStart = p.LastIndexOf("#{", StringComparison.Ordinal);
        if (guidStart < 0)
            return null;
        return p[..guidStart].Replace('#', '\\').ToUpperInvariant();
    }

    /// <summary>
    /// The interface GUIDs a device's driver was told to register, from
    /// <c>Device Parameters\DeviceInterfaceGUIDs</c> (REG_MULTI_SZ; written by
    /// the bind script, Zadig/libwdi and most WinUSB INFs) or the singular
    /// <c>DeviceInterfaceGUID</c> some installers use. Empty if none or unreadable.
    /// </summary>
    public static List<Guid> ReadDeviceInterfaceGuids(string instanceId)
    {
        var result = new List<Guid>();
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\{instanceId}\Device Parameters");
            if (key is null)
                return result;

            var values = new List<string>();
            if (key.GetValue("DeviceInterfaceGUIDs") is string[] many)
                values.AddRange(many);
            else if (key.GetValue("DeviceInterfaceGUIDs") is string oneOfMany)
                values.Add(oneOfMany);
            if (key.GetValue("DeviceInterfaceGUID") is string one)
                values.Add(one);

            foreach (string v in values)
                if (Guid.TryParse(v.Trim(), out Guid g) && !result.Contains(g))
                    result.Add(g);
        }
        catch (Exception)
        {
            // Unreadable registry is not fatal: the bridge GUID is tried anyway.
        }
        return result;
    }

    /// <summary>The device's function driver service name (e.g. xusb22, WINUSB), or null.</summary>
    public static string? ReadService(string instanceId)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\{instanceId}");
            return key?.GetValue("Service") as string;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool GetAssociatedInterface(IntPtr handle, byte index, out IntPtr associated)
        => WinUsb_GetAssociatedInterface(handle, index, out associated);

    public static bool QueryInterfaceSettings(IntPtr handle, out USB_INTERFACE_DESCRIPTOR descriptor)
        => WinUsb_QueryInterfaceSettings(handle, 0, out descriptor);

    public static bool QueryPipe(IntPtr handle, byte pipeIndex, out WINUSB_PIPE_INFORMATION info)
        => WinUsb_QueryPipe(handle, 0, pipeIndex, out info);

    public static bool Read(IntPtr handle, byte pipeId, byte[] buffer, out int transferred)
        => WinUsb_ReadPipe(handle, pipeId, buffer, buffer.Length, out transferred, IntPtr.Zero);

    public static bool Write(IntPtr handle, byte pipeId, byte[] buffer, out int transferred)
        => WinUsb_WritePipe(handle, pipeId, buffer, buffer.Length, out transferred, IntPtr.Zero);

    /// <summary>
    /// Bounds a blocking read so a silent wheel cannot wedge the reader thread.
    /// </summary>
    public static bool SetPipeTimeout(IntPtr handle, byte pipeId, uint milliseconds)
        => WinUsb_SetPipePolicy(handle, pipeId, PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref milliseconds);

    public static void AbortPipe(IntPtr handle, byte pipeId) => WinUsb_AbortPipe(handle, pipeId);

    public static void Free(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
            WinUsb_Free(handle);
    }
}
