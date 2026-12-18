<#
.SYNOPSIS
    Binds a clone Xbox 360 Wireless Gaming Receiver (USB\VID_045E&PID_0291) to
    the signed in-box Microsoft driver (xusb22.inf).

.DESCRIPTION
    The automated version of README "Setup -> 1. Receiver": Device Manager ->
    Update driver -> Let me pick -> Xbox 360 Peripherals -> "Xbox 360 Wireless
    Receiver for Windows".

    It uses SetupAPI directly: opens the one device, restricts driver search to
    %windir%\INF\xusb22.inf (DI_ENUMSINGLEINF), builds the class driver list,
    picks the entry the INF declares for the genuine receiver
    (USB\VID_045E&PID_0719) and installs it on this device with DiInstallDevice.

    No INF is modified or added, test signing is not touched, and no other
    device is affected. If the device has no class yet (an unknown device), its
    class is set to the INF's class (XnaComposite) first, which is what Device
    Manager does when you pick a driver from another class.

.PARAMETER InstanceId
    Device instance ID to bind. Defaults to the single present device matching
    USB\VID_045E&PID_0291\*.

.PARAMETER WhatIf
    Dry run: show the device and the candidate drivers in xusb22.inf, and which
    one would be installed. Changes nothing.

.PARAMETER Force
    Reinstall even if the device is already bound to xusb22 and working.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\bind-clone-receiver.ps1 -WhatIf

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\bind-clone-receiver.ps1
#>

param(
    [string]$InstanceId,
    [switch]$WhatIf,
    [switch]$Force,
    [string]$InfPath = (Join-Path $env:windir 'INF\xusb22.inf')
)

$ErrorActionPreference = 'Stop'

function Write-Good([string]$Text) { Write-Host "  [ ok ] $Text" -ForegroundColor Green }
function Write-Bad([string]$Text)  { Write-Host "  [fail] $Text" -ForegroundColor Red }
function Write-Info([string]$Text) { Write-Host "         $Text" }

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
        Where-Object { $_.InstanceId -like 'USB\VID_045E&PID_0291\*' })
    if ($dev.Count -eq 0) {
        Write-Bad 'No clone receiver (USB\VID_045E&PID_0291) is plugged in.'
        exit 1
    }
    if ($dev.Count -gt 1) {
        Write-Bad 'More than one PID_0291 device is present; pick one with -InstanceId:'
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

if (-not $Force -and $dev.Status -eq 'OK' -and $service -eq 'xusb22') {
    Write-Good 'Already bound to the in-box xusb22 driver. Nothing to do (use -Force to reinstall).'
    exit 0
}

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
    public bool IsReceiver;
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
    const int ERROR_INSUFFICIENT_BUFFER = 122;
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

    // The receiver entry is the one the INF declares for the genuine receiver's
    // hardware ID. Never the wired controller (PID_028E) or anything else.
    static XusbCandidate Pick(List<XusbCandidate> list, string inf) {
        string infName = Path.GetFileName(inf);
        XusbCandidate chosen = null;
        foreach (XusbCandidate c in list) {
            bool sameInf = c.InfFile != null &&
                string.Equals(Path.GetFileName(c.InfFile), infName, StringComparison.OrdinalIgnoreCase);
            c.IsReceiver = sameInf && IdsHave(c, "VID_045E&PID_0719");
            if (c.IsReceiver && chosen == null) chosen = c;
        }
        return chosen;
    }

    public static XusbBindResult Run(string instanceId, string inf, bool dryRun) {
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

            r.Candidates = Build(set, dev, inf);
            r.Chosen = Pick(r.Candidates, inf);

            if (r.Chosen == null && devClass != infClass) {
                if (dryRun) {
                    r.Log.Add("Device class differs from the INF class; a real run sets the device class to " +
                              infClass.ToString("B") + " first. Listing the INF's drivers without the device:");
                    r.Candidates = ListWithoutDevice(infClass, inf);
                    r.Chosen = Pick(r.Candidates, inf);
                } else {
                    r.Log.Add("Setting device class to " + className + " " + infClass.ToString("B"));
                    SetupDiDestroyDriverInfoList(set, dev, SPDIT_CLASSDRIVER);
                    byte[] g = Encoding.Unicode.GetBytes(infClass.ToString("B") + "\0");
                    if (!SetupDiSetDeviceRegistryPropertyW(set, dev, SPDRP_CLASSGUID, g, (uint)g.Length))
                        throw Fail("SetupDiSetDeviceRegistryProperty(SPDRP_CLASSGUID)");
                    r.Candidates = Build(set, dev, inf);
                    r.Chosen = Pick(r.Candidates, inf);
                }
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
}
'@

if (-not ('XusbBinder' -as [type])) { Add-Type -TypeDefinition $source -Language CSharp }

Write-Host ''
Write-Host ($(if ($WhatIf) { 'Dry run' } else { 'Binding' })) -ForegroundColor Cyan
try {
    $result = [XusbBinder]::Run($InstanceId, $InfPath, [bool]$WhatIf)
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
    $mark = if ($c.IsReceiver) { '=>' } else { '  ' }
    Write-Host ("  {0} [{1}] {2}  (section {3}, v{4})" -f $mark, $c.Index, $c.Description, $c.Section, $c.Version)
    Write-Host ("        ids: {0}" -f ($c.HardwareIds -join ', ')) -ForegroundColor Gray
}

if (-not $result.Chosen) {
    Write-Bad 'No entry for the wireless receiver (USB\VID_045E&PID_0719) was found in the INF. Nothing installed.'
    exit 1
}

if ($WhatIf) {
    Write-Good "Would install '$($result.Chosen.Description)' on $InstanceId. Nothing was changed."
    exit 0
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

if ($after.Status -eq 'OK') {
    Write-Good 'Receiver is bound to the in-box driver. Now pair the wheel: receiver button, then the wheel connect button.'
    exit 0
}
Write-Bad "Driver installed but the device status is '$($after.Status)'. Try unplugging and replugging the receiver."
exit 1
