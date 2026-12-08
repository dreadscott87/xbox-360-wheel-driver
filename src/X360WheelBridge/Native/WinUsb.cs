using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace X360WheelBridge.Native;

/// <summary>
/// Minimal SetupAPI + WinUSB binding: enough to enumerate USB devices, open
/// the Xbox 360 wireless receiver, and move interrupt packets in both
/// directions. Only used by the raw backend, which needs the receiver bound to
/// WinUSB rather than to the in-box xusb22 driver.
/// </summary>
internal static class WinUsb
{
    // GUID_DEVINTERFACE_USB_DEVICE: registered by the USB stack for every USB
    // device, whatever function driver is loaded on top.
    private static readonly Guid UsbDeviceInterface =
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

    /// <summary>Device interface paths of every present USB device.</summary>
    public static IEnumerable<string> EnumerateUsbDevicePaths()
    {
        var guid = UsbDeviceInterface;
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
            FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);

    public static bool Initialize(SafeFileHandle device, out IntPtr handle)
        => WinUsb_Initialize(device, out handle);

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
