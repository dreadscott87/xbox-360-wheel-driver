<#
.SYNOPSIS
    Binds the Xbox 360 Wireless Gaming Receiver (clone USB\VID_045E&PID_0291
    or genuine PID_0719) to an in-box Windows driver: the Microsoft Xbox 360
    driver (xusb22.inf), or generic WinUSB (winusb.inf) for the bridge's raw
    mode. No Zadig, no Device Manager.

.DESCRIPTION
    -Driver Xusb (default) is the automated version of README "Setup ->
    1. Receiver": Device Manager -> Update driver -> Let me pick -> Xbox 360
    Peripherals -> "Xbox 360 Wireless Receiver for Windows". It is also the way
    back from WinUSB.

    -Driver WinUSB binds the receiver to the in-box "WinUsb Device" entry of
    %windir%\INF\winusb.inf (class USBDevice), which is what Zadig's WinUSB
    option amounts to, without Zadig's generated INF or self-signed catalog.

    Either way it uses SetupAPI directly: opens the one device, restricts the
    driver search to the one in-box INF (DI_ENUMSINGLEINF), builds the class
    driver list, picks the wanted entry and installs it on this device with
    DiInstallDevice. If the device's class differs from the INF's (unknown
    device, or switching between XnaComposite and USBDevice), the device's
    class is set to the INF's first, as Device Manager does when you pick a
    driver from another class.

    No INF is created or modified, test signing is not touched, and no other
    device is affected.

    In-box winusb.inf registers no device interface by itself, and the hub's
    GUID_DEVINTERFACE_USB_DEVICE path cannot be used with WinUsb_Initialize
    (it belongs to the hub's PDO). So -Driver WinUSB also writes the device's
    Device Parameters\DeviceInterfaceGUIDs = the project's WinUSB interface
    GUID {7E1C4F2A-3B60-4E5D-9A21-5C0F1B8D2E47} (what Zadig/libwdi do with a
    random GUID), restarts the device if needed, and then opens that interface
    with CreateFile + WinUsb_Initialize, exactly as the bridge's raw mode does.
    -Driver Xusb removes the value again.

.PARAMETER Driver
    Xusb (default): the Microsoft Xbox 360 receiver driver.
    WinUSB: generic WinUSB, for `WheelBridge --backend Raw` and `discover`.

.PARAMETER InstanceId
    Device instance ID to bind. Defaults to the single present device matching
    USB\VID_045E&PID_0291\* or USB\VID_045E&PID_0719\*.

.PARAMETER WhatIf
    Dry run: show the device and the candidate drivers in the INF, and which
    one would be installed. Changes nothing.

.PARAMETER Force
    Reinstall even if the device is already on the requested driver and working.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\bind-clone-receiver.ps1 -Driver WinUSB -WhatIf

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\bind-clone-receiver.ps1 -Driver WinUSB

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\bind-clone-receiver.ps1
    # back to the Xbox 360 driver
#>

param(
    [ValidateSet('Xusb', 'WinUSB')]
    [string]$Driver = 'Xusb',
    [string]$InstanceId,
    [switch]$WhatIf,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'

# The project's WinUSB device interface GUID. Must match
# WinUsb.BridgeInterfaceGuid in src/X360WheelBridge/Native/WinUsb.cs.
$BridgeInterfaceGuid = '{7E1C4F2A-3B60-4E5D-9A21-5C0F1B8D2E47}'

function Write-Good([string]$Text) { Write-Host "  [ ok ] $Text" -ForegroundColor Green }
function Write-Bad([string]$Text)  { Write-Host "  [fail] $Text" -ForegroundColor Red }
function Write-Info([string]$Text) { Write-Host "         $Text" }

# Target per driver: INF, the service it installs, and a human name.
if ($Driver -eq 'WinUSB') {
    $InfPath       = Join-Path $env:windir 'INF\winusb.inf'
    $targetService = 'WinUSB'
    $targetName    = 'WinUSB (in-box "WinUsb Device")'
} else {
    $InfPath       = Join-Path $env:windir 'INF\xusb22.inf'
    $targetService = 'xusb22'
    $targetName    = 'Xbox 360 Wireless Receiver for Windows (xusb22)'
}

if (-not [Environment]::Is64BitProcess) {
    Write-Bad 'Run this from 64-bit PowerShell (the SetupAPI structure layouts below are x64).'
    exit 2
}
if (-not (Test-Path -LiteralPath $InfPath)) {
    Write-Bad "In-box driver INF not found: $InfPath"
    exit 2
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $WhatIf -and -not $isAdmin) {
    Write-Bad 'Installing a driver needs an elevated (Administrator) PowerShell. Use -WhatIf for a dry run.'
    exit 2
}

# --- find the device --------------------------------------------------------

if ($InstanceId) {
    $dev = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -eq $InstanceId }
    if (-not $dev) { Write-Bad "No present device with instance ID $InstanceId"; exit 1 }
} else {
    $dev = @(Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like 'USB\VID_045E&PID_0291\*' -or
                       $_.InstanceId -like 'USB\VID_045E&PID_0719\*' })
    if ($dev.Count -eq 0) {
        Write-Bad 'No Xbox 360 wireless receiver (USB\VID_045E&PID_0291 or PID_0719) is plugged in.'
        exit 1
    }
    if ($dev.Count -gt 1) {
        Write-Bad 'More than one receiver is present; pick one with -InstanceId:'
        $dev | ForEach-Object { Write-Info $_.InstanceId }
        exit 1
    }
    $dev = $dev[0]
}
$InstanceId = $dev.InstanceId

# Only ever operate on a Microsoft-VID USB device: this script must not touch
# anything else.
if ($InstanceId -notlike 'USB\VID_045E&PID_*') {
    Write-Bad "Refusing: $InstanceId is not a USB\VID_045E device."
    exit 1
}

function Get-DevProp([string]$Id, [string]$Key) {
    try { (Get-PnpDeviceProperty -InstanceId $Id -KeyName $Key -ErrorAction Stop).Data } catch { $null }
}

Write-Host ''
Write-Host 'Device' -ForegroundColor Cyan
Write-Info "Instance ID : $InstanceId"
Write-Info "Name        : $($dev.FriendlyName)"
Write-Info "Status      : $($dev.Status)"
Write-Info "Class       : $($dev.Class)"
$service = Get-DevProp $InstanceId 'DEVPKEY_Device_Service'
Write-Info "Service     : $service"
Write-Info "Target      : $targetName"

# --- SetupAPI ---------------------------------------------------------------

$source = @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public class XusbCandidate {
    public int Index;
    public string Description, Manufacturer, Provider, Section, InfFile, Version;
    public string[] HardwareIds;
    public bool IsTarget;
}

public class XusbBindResult {
    public List<XusbCandidate> Candidates = new List<XusbCandidate>();
    public List<string> Log = new List<string>();
    public XusbCandidate Chosen;
    public bool Installed, NeedReboot;
}

public static class XusbBinder {
    const uint DI_ENUMSINGLEINF = 0x00010000;
    const uint DI_QUIETINSTALL = 0x00800000;
    const uint DI_FLAGSEX_ALLOWEXCLUDEDDRVS = 0x00000800;
    const uint SPDIT_CLASSDRIVER = 1;
    const uint SPDRP_CLASSGUID = 8;
    const uint DIIDFLAG_NOFINISHINSTALLUI = 2;
    const int ERROR_NO_MORE_ITEMS = 259;
    static readonly IntPtr INVALID_HANDLE = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA {
        public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SP_DEVINSTALL_PARAMS {
        public uint cbSize, Flags, FlagsEx;
        public IntPtr hwndParent, InstallMsgHandler, InstallMsgHandlerContext, FileQueue;
        public UIntPtr ClassInstallReserved;
        public uint Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DriverPath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SP_DRVINFO_DATA {
        public uint cbSize, DriverType;
        public UIntPtr Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string MfgName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProviderName;
        public long DriverDate;
        public ulong DriverVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVICE_INTERFACE_DATA {
        public uint cbSize; public Guid InterfaceClassGuid; public uint Flags; public IntPtr Reserved;
    }

    // Fixed part of SP_DRVINFO_DETAIL_DATA_W on x64.
    const int DETAIL_CBSIZE = 1584, OFF_COMPAT_OFFSET = 12, OFF_COMPAT_LEN = 16,
              OFF_SECTION = 32, OFF_INFFILE = 544, OFF_HWID = 1576;

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr ClassGuid, IntPtr hwnd);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid ClassGuid, IntPtr hwnd);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string id, IntPtr hwnd, uint flags, IntPtr dev);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInstallParamsW(IntPtr set, IntPtr dev, ref SP_DEVINSTALL_PARAMS p);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiSetDeviceInstallParamsW(IntPtr set, IntPtr dev, ref SP_DEVINSTALL_PARAMS p);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiBuildDriverInfoList(IntPtr set, IntPtr dev, uint type);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDriverInfoList(IntPtr set, IntPtr dev, uint type);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiEnumDriverInfoW(IntPtr set, IntPtr dev, uint type, uint index, ref SP_DRVINFO_DATA d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDriverInfoDetailW(IntPtr set, IntPtr dev, ref SP_DRVINFO_DATA d, IntPtr buf, uint size, out uint required);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiSetSelectedDriverW(IntPtr set, IntPtr dev, ref SP_DRVINFO_DATA d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, IntPtr dev, uint prop, byte[] buf, uint size);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetINFClassW(string inf, out Guid cls, StringBuilder name, uint size, out uint required);
    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool DiInstallDevice(IntPtr hwnd, IntPtr set, IntPtr dev, ref SP_DRVINFO_DATA d, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool needReboot);

    // For the post-install WinUSB check: the same path the bridge opens.
    const uint DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10;
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr SetupDiGetClassDevsW(ref Guid cls, IntPtr enumerator, IntPtr hwnd, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr dev, ref Guid cls, uint index, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr buf, uint size, out uint required, IntPtr dev);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_Initialize(IntPtr device, out IntPtr iface);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_Free(IntPtr iface);

    static Exception Fail(string step) {
        int err = Marshal.GetLastWin32Error();
        return new Win32Exception(err, step + " failed: " + new Win32Exception(err).Message + " (0x" + err.ToString("X8") + ")");
    }

    static SP_DRVINFO_DATA NewDrv() {
        SP_DRVINFO_DATA d = new SP_DRVINFO_DATA();
        d.cbSize = (uint)Marshal.SizeOf(typeof(SP_DRVINFO_DATA));
        return d;
    }

    static SP_DEVINFO_DATA ReadDev(IntPtr dev) {
        return (SP_DEVINFO_DATA)Marshal.PtrToStructure(dev, typeof(SP_DEVINFO_DATA));
    }

    // Restrict the search to one INF and build the class driver list. dev may
    // be IntPtr.Zero (device-less set, used for a dry run listing).
    static List<XusbCandidate> Build(IntPtr set, IntPtr dev, string inf) {
        SP_DEVINSTALL_PARAMS p = new SP_DEVINSTALL_PARAMS();
        p.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINSTALL_PARAMS));
        if (!SetupDiGetDeviceInstallParamsW(set, dev, ref p)) throw Fail("SetupDiGetDeviceInstallParams");
        p.DriverPath = inf;
        p.Flags |= DI_ENUMSINGLEINF | DI_QUIETINSTALL;
        p.FlagsEx |= DI_FLAGSEX_ALLOWEXCLUDEDDRVS;
        if (!SetupDiSetDeviceInstallParamsW(set, dev, ref p)) throw Fail("SetupDiSetDeviceInstallParams");
        if (!SetupDiBuildDriverInfoList(set, dev, SPDIT_CLASSDRIVER)) throw Fail("SetupDiBuildDriverInfoList");

        List<XusbCandidate> list = new List<XusbCandidate>();
        for (uint i = 0; ; i++) {
            SP_DRVINFO_DATA d = NewDrv();
            if (!SetupDiEnumDriverInfoW(set, dev, SPDIT_CLASSDRIVER, i, ref d)) {
                if (Marshal.GetLastWin32Error() == ERROR_NO_MORE_ITEMS) break;
                throw Fail("SetupDiEnumDriverInfo");
            }
            XusbCandidate c = new XusbCandidate();
            c.Index = (int)i;
            c.Description = d.Description;
            c.Manufacturer = d.MfgName;
            c.Provider = d.ProviderName;
            ulong v = d.DriverVersion;
            c.Version = (v >> 48) + "." + ((v >> 32) & 0xFFFF) + "." + ((v >> 16) & 0xFFFF) + "." + (v & 0xFFFF);
            ReadDetail(set, dev, ref d, c);
            list.Add(c);
        }
        return list;
    }

    static void ReadDetail(IntPtr set, IntPtr dev, ref SP_DRVINFO_DATA d, XusbCandidate c) {
        uint required;
        SetupDiGetDriverInfoDetailW(set, dev, ref d, IntPtr.Zero, 0, out required);
        if (required < DETAIL_CBSIZE) required = DETAIL_CBSIZE + 1024;
        IntPtr buf = Marshal.AllocHGlobal((int)required);
        try {
            for (int i = 0; i < (int)required; i++) Marshal.WriteByte(buf, i, 0);
            Marshal.WriteInt32(buf, 0, DETAIL_CBSIZE);
            uint dummy;
            if (!SetupDiGetDriverInfoDetailW(set, dev, ref d, buf, required, out dummy)) throw Fail("SetupDiGetDriverInfoDetail");
            c.Section = Marshal.PtrToStringUni(IntPtr.Add(buf, OFF_SECTION));
            c.InfFile = Marshal.PtrToStringUni(IntPtr.Add(buf, OFF_INFFILE));
            List<string> ids = new List<string>();
            string hwid = Marshal.PtrToStringUni(IntPtr.Add(buf, OFF_HWID));
            if (!string.IsNullOrEmpty(hwid)) ids.Add(hwid);
            int compatOff = Marshal.ReadInt32(buf, OFF_COMPAT_OFFSET);
            int compatLen = Marshal.ReadInt32(buf, OFF_COMPAT_LEN);
            if (compatOff > 0 && compatLen > 0) {
                string multi = Marshal.PtrToStringUni(IntPtr.Add(buf, OFF_HWID + compatOff * 2), compatLen);
                foreach (string s in multi.Split('\0')) if (s.Length > 0) ids.Add(s);
            }
            c.HardwareIds = ids.ToArray();
        } finally {
            Marshal.FreeHGlobal(buf);
        }
    }

    static bool IdsHave(XusbCandidate c, string needle) {
        if (c.HardwareIds == null) return false;
        foreach (string id in c.HardwareIds)
            if (id.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    static bool Eq(string a, string b) {
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    // xusb: the entry the INF declares for the genuine receiver's hardware ID,
    //       never the wired controller (PID_028E) or anything else.
    // winusb: the generic "WinUsb Device" entry (section WINUSB). It matches
    //       no Xbox hardware ID, so it is chosen by description / section;
    //       an entry for USB\MS_COMP_WINUSB is preferred if there are several.
    static XusbCandidate Pick(List<XusbCandidate> list, string inf, string mode) {
        string infName = Path.GetFileName(inf);
        XusbCandidate chosen = null;
        foreach (XusbCandidate c in list) {
            bool sameInf = c.InfFile != null && Eq(Path.GetFileName(c.InfFile), infName);
            if (mode == "winusb")
                c.IsTarget = sameInf && (Eq(c.Description, "WinUsb Device") || Eq(c.Section, "WINUSB"));
            else
                c.IsTarget = sameInf && IdsHave(c, "VID_045E&PID_0719");
            if (!c.IsTarget) continue;
            if (chosen == null || (mode == "winusb" && !IdsHave(chosen, "MS_COMP_WINUSB") && IdsHave(c, "MS_COMP_WINUSB")))
                chosen = c;
        }
        return chosen;
    }

    public static XusbBindResult Run(string instanceId, string inf, string mode, bool dryRun) {
        XusbBindResult r = new XusbBindResult();

        Guid infClass;
        StringBuilder className = new StringBuilder(64);
        uint req;
        if (!SetupDiGetINFClassW(inf, out infClass, className, (uint)className.Capacity, out req))
            throw Fail("SetupDiGetINFClass");
        r.Log.Add("INF class    : " + className + " " + infClass.ToString("B"));

        IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (set == INVALID_HANDLE) throw Fail("SetupDiCreateDeviceInfoList");
        IntPtr dev = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(SP_DEVINFO_DATA)));
        try {
            SP_DEVINFO_DATA dd = new SP_DEVINFO_DATA();
            dd.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
            Marshal.StructureToPtr(dd, dev, false);
            if (!SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, dev)) throw Fail("SetupDiOpenDeviceInfo");
            Guid devClass = ReadDev(dev).ClassGuid;
            r.Log.Add("Device class : " + devClass.ToString("B"));

            // The class driver list only holds drivers of the device's class,
            // so with a different class this is normally empty (an unknown
            // device with no class may still list them, which is how the
            // first xusb bind on the test PC went).
            r.Candidates = Build(set, dev, inf);
            r.Chosen = Pick(r.Candidates, inf, mode);

            if (r.Chosen == null && devClass != infClass) {
                if (dryRun) {
                    r.Log.Add("Device class differs from the INF class; a real run sets the device class to " +
                              infClass.ToString("B") + " first. Listing the INF's drivers without the device:");
                    r.Candidates = ListWithoutDevice(infClass, inf);
                    r.Chosen = Pick(r.Candidates, inf, mode);
                    return r;
                }
                // Check the INF really has the entry before changing anything.
                XusbCandidate probe = Pick(ListWithoutDevice(infClass, inf), inf, mode);
                if (probe == null) {
                    r.Log.Add("The INF has no matching entry; device class left unchanged.");
                    r.Candidates = ListWithoutDevice(infClass, inf);
                    Pick(r.Candidates, inf, mode);
                    return r;
                }
                r.Log.Add("Setting device class to " + className + " " + infClass.ToString("B"));
                byte[] g = Encoding.Unicode.GetBytes(infClass.ToString("B") + "\0");
                if (!SetupDiSetDeviceRegistryPropertyW(set, dev, SPDRP_CLASSGUID, g, (uint)g.Length))
                    throw Fail("SetupDiSetDeviceRegistryProperty(SPDRP_CLASSGUID)");
                SetupDiDestroyDriverInfoList(set, dev, SPDIT_CLASSDRIVER);
                r.Candidates = Build(set, dev, inf);
                r.Chosen = Pick(r.Candidates, inf, mode);
                if (r.Chosen == null)
                    r.Log.Add("Class set, but the entry did not appear for the device. Re-run with the other -Driver to restore it.");
            }

            if (r.Chosen == null || dryRun) return r;

            SP_DRVINFO_DATA d = NewDrv();
            if (!SetupDiEnumDriverInfoW(set, dev, SPDIT_CLASSDRIVER, (uint)r.Chosen.Index, ref d)) throw Fail("SetupDiEnumDriverInfo");
            if (!SetupDiSetSelectedDriverW(set, dev, ref d)) throw Fail("SetupDiSetSelectedDriver");
            bool reboot;
            if (!DiInstallDevice(IntPtr.Zero, set, dev, ref d, DIIDFLAG_NOFINISHINSTALLUI, out reboot)) throw Fail("DiInstallDevice");
            r.Installed = true;
            r.NeedReboot = reboot;
            return r;
        } finally {
            SetupDiDestroyDriverInfoList(set, dev, SPDIT_CLASSDRIVER);
            SetupDiDestroyDeviceInfoList(set);
            Marshal.FreeHGlobal(dev);
        }
    }

    static List<XusbCandidate> ListWithoutDevice(Guid cls, string inf) {
        IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (set == INVALID_HANDLE) throw Fail("SetupDiCreateDeviceInfoList");
        try {
            return Build(set, IntPtr.Zero, inf);
        } finally {
            SetupDiDestroyDriverInfoList(set, IntPtr.Zero, SPDIT_CLASSDRIVER);
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    // Does what RawBackend.Open does: find the device interface of class
    // interfaceGuid belonging to instanceId, CreateFile it and
    // WinUsb_Initialize it. Returns null on success, else the reason.
    public static string ProbeWinUsb(string instanceId, string interfaceGuid) {
        Guid cls = new Guid(interfaceGuid);
        string needle = instanceId.Replace('\\', '#');
        IntPtr set = SetupDiGetClassDevsW(ref cls, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == INVALID_HANDLE) return Fail("SetupDiGetClassDevs").Message;
        string path = null;
        try {
            for (uint i = 0; path == null; i++) {
                SP_DEVICE_INTERFACE_DATA d = new SP_DEVICE_INTERFACE_DATA();
                d.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref cls, i, ref d)) break;
                uint required;
                SetupDiGetDeviceInterfaceDetailW(set, ref d, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required == 0) continue;
                IntPtr buf = Marshal.AllocHGlobal((int)required);
                try {
                    Marshal.WriteInt32(buf, 8); // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W on x64
                    uint dummy;
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref d, buf, required, out dummy, IntPtr.Zero)) continue;
                    string p = Marshal.PtrToStringUni(IntPtr.Add(buf, 4));
                    if (p != null && p.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) path = p;
                } finally {
                    Marshal.FreeHGlobal(buf);
                }
            }
        } finally {
            SetupDiDestroyDeviceInfoList(set);
        }
        if (path == null) return "no " + cls.ToString("B") + " interface is present for " + instanceId;

        IntPtr h = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000080, IntPtr.Zero);
        if (h == INVALID_HANDLE) return Fail("CreateFile(" + path + ")").Message;
        try {
            IntPtr iface;
            if (!WinUsb_Initialize(h, out iface)) return Fail("WinUsb_Initialize(" + path + ")").Message;
            WinUsb_Free(iface);
            return null;
        } finally {
            CloseHandle(h);
        }
    }
}
'@

if (-not ('XusbBinder' -as [type])) { Add-Type -TypeDefinition $source -Language CSharp }

# --- DeviceInterfaceGUIDs -----------------------------------------------------

$devParams = "HKLM:\SYSTEM\CurrentControlSet\Enum\$InstanceId\Device Parameters"

function Get-InterfaceGuids {
    try { @((Get-ItemProperty -LiteralPath $devParams -Name DeviceInterfaceGUIDs -ErrorAction Stop).DeviceInterfaceGUIDs) }
    catch { @() }
}

function Set-BridgeInterfaceGuid {
    if (-not (Test-Path -LiteralPath $devParams)) { New-Item -Path $devParams -Force | Out-Null }
    New-ItemProperty -LiteralPath $devParams -Name DeviceInterfaceGUIDs -PropertyType MultiString `
        -Value @($BridgeInterfaceGuid) -Force | Out-Null
}

function Restart-Receiver {
    & pnputil.exe /restart-device "$InstanceId" | Out-Null
    if ($LASTEXITCODE -ne 0) {
        # Older pnputil without /restart-device.
        Disable-PnpDevice -InstanceId $InstanceId -Confirm:$false
        Enable-PnpDevice -InstanceId $InstanceId -Confirm:$false
    }
    Start-Sleep -Seconds 2
}

# Opens the bridge interface like raw mode; on failure restarts the device once
# (WinUSB only reads DeviceInterfaceGUIDs when it starts) and tries again.
# Returns $null on success, else the reason.
function Test-RawOpen {
    $why = [XusbBinder]::ProbeWinUsb($InstanceId, $BridgeInterfaceGuid)
    if ($null -eq $why) { return $null }
    Write-Info "Open check: $why"
    Write-Info 'Restarting the device so WinUSB picks up DeviceInterfaceGUIDs...'
    Restart-Receiver
    return [XusbBinder]::ProbeWinUsb($InstanceId, $BridgeInterfaceGuid)
}

$guidsNow = Get-InterfaceGuids
Write-Info "Interface GUIDs: $(if ($guidsNow.Count) { $guidsNow -join ', ' } else { 'none' })"

# Already on the requested driver? Then only the interface GUID may need fixing.
if (-not $Force -and $dev.Status -eq 'OK' -and $service -eq $targetService) {
    if ($Driver -eq 'WinUSB') {
        if ($WhatIf) {
            Write-Good "Already bound to $targetName. A real run would make sure DeviceInterfaceGUIDs = $BridgeInterfaceGuid and test the open."
            exit 0
        }
        if (-not ($guidsNow -contains $BridgeInterfaceGuid)) {
            Write-Info "Setting DeviceInterfaceGUIDs = $BridgeInterfaceGuid"
            Set-BridgeInterfaceGuid
        }
        $why = Test-RawOpen
        if ($null -eq $why) {
            Write-Good "Already bound to $targetName, and the receiver opens the way raw mode does."
            exit 0
        }
        Write-Bad "Bound to WinUSB, but raw mode still cannot open it: $why"
        exit 1
    }
    if ($guidsNow.Count -gt 0) {
        if ($WhatIf) {
            Write-Good "Already bound to $targetName. A real run would remove the leftover DeviceInterfaceGUIDs value."
            exit 0
        }
        Remove-ItemProperty -LiteralPath $devParams -Name DeviceInterfaceGUIDs -ErrorAction SilentlyContinue
        Write-Info 'Removed the leftover DeviceInterfaceGUIDs value.'
    }
    Write-Good "Already bound to $targetName. Nothing to do (use -Force to reinstall)."
    exit 0
}

Write-Host ''
Write-Host ($(if ($WhatIf) { 'Dry run' } else { 'Binding' })) -ForegroundColor Cyan
try {
    $result = [XusbBinder]::Run($InstanceId, $InfPath, $Driver.ToLowerInvariant(), [bool]$WhatIf)
} catch {
    $e = $_.Exception
    while ($e.InnerException) { $e = $e.InnerException }
    Write-Bad $e.Message
    exit 1
}
$result.Log | ForEach-Object { Write-Info $_ }

Write-Host ''
Write-Host "Candidate drivers in $InfPath" -ForegroundColor Cyan
foreach ($c in $result.Candidates) {
    $mark = if ($c -eq $result.Chosen) { '=>' } elseif ($c.IsTarget) { ' *' } else { '  ' }
    Write-Host ("  {0} [{1}] {2}  (section {3}, v{4})" -f $mark, $c.Index, $c.Description, $c.Section, $c.Version)
    Write-Host ("        ids: {0}" -f ($c.HardwareIds -join ', ')) -ForegroundColor Gray
}

if (-not $result.Chosen) {
    Write-Bad "No '$targetName' entry was found in $InfPath. Nothing installed."
    exit 1
}

if ($WhatIf) {
    if ($Driver -eq 'WinUSB') {
        Write-Info "A real run also sets DeviceInterfaceGUIDs = $BridgeInterfaceGuid for this device."
    } elseif ($guidsNow.Count -gt 0) {
        Write-Info 'A real run also removes the DeviceInterfaceGUIDs value.'
    }
    Write-Good "Would install '$($result.Chosen.Description)' on $InstanceId. Nothing was changed."
    exit 0
}

# WinUSB reads DeviceInterfaceGUIDs when it starts; xusb22 ignores it, so it
# is removed on the way back to keep the device as Windows would have it.
if ($Driver -eq 'WinUSB') {
    Write-Info "Setting DeviceInterfaceGUIDs = $BridgeInterfaceGuid"
    Set-BridgeInterfaceGuid
} elseif ($guidsNow.Count -gt 0) {
    Remove-ItemProperty -LiteralPath $devParams -Name DeviceInterfaceGUIDs -ErrorAction SilentlyContinue
    Write-Info 'Removed the DeviceInterfaceGUIDs value.'
}

Start-Sleep -Seconds 2
$after = Get-PnpDevice -InstanceId $InstanceId -ErrorAction SilentlyContinue
$svc   = Get-DevProp $InstanceId 'DEVPKEY_Device_Service'
$desc  = Get-DevProp $InstanceId 'DEVPKEY_Device_DriverDesc'
$infU  = Get-DevProp $InstanceId 'DEVPKEY_Device_DriverInfPath'
$ver   = Get-DevProp $InstanceId 'DEVPKEY_Device_DriverVersion'

Write-Host ''
Write-Host 'Result' -ForegroundColor Cyan
Write-Info "Status  : $($after.Status)"
Write-Info "Name    : $($after.FriendlyName)"
Write-Info "Class   : $($after.Class)"
Write-Info "Driver  : $desc ($infU, $ver, service $svc)"
if ($result.NeedReboot) { Write-Host '  A reboot is required to finish.' -ForegroundColor Yellow }

if ($after.Status -ne 'OK') {
    Write-Bad "Driver installed but the device status is '$($after.Status)'. Try unplugging and replugging the receiver."
    exit 1
}

if ($Driver -eq 'WinUSB') {
    # Set it again in case the install recreated the key, then open.
    if (-not ((Get-InterfaceGuids) -contains $BridgeInterfaceGuid)) { Set-BridgeInterfaceGuid }
    $probe = Test-RawOpen
    if ($probe) {
        Write-Bad "Bound to WinUSB, but raw mode cannot open it: $probe"
        exit 1
    }
    Write-Good 'Receiver is on WinUSB and opens the way the bridge does. Next: WheelBridge info, then monitor --backend Raw.'
    Write-Info 'XInput no longer sees the wheel. Re-run without -Driver to go back to the Xbox 360 driver.'
} else {
    Write-Good 'Receiver is bound to the Xbox 360 driver. If the wheel is not seen, pair it: receiver button, then the wheel connect button.'
}
exit 0
