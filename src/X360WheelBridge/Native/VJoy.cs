using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace X360WheelBridge.Native;

public enum VjdStat
{
    Own = 0,   // owned by this application
    Free = 1,  // not owned by anybody
    Busy = 2,  // owned by another application
    Miss = 3,  // missing: does not exist, or the driver is down
    Unknown = 4,
}

/// <summary>HID usage IDs accepted by <see cref="VJoy.SetAxis"/>.</summary>
public static class HidUsage
{
    public const uint X = 0x30;
    public const uint Y = 0x31;
    public const uint Z = 0x32;
    public const uint RX = 0x33;
    public const uint RY = 0x34;
    public const uint RZ = 0x35;
    public const uint SL0 = 0x36;
    public const uint SL1 = 0x37;
    public const uint WHL = 0x38;
    public const uint POV = 0x39;

    public static bool TryParse(string name, out uint usage)
    {
        switch (name.Trim().ToUpperInvariant())
        {
            case "X": usage = X; return true;
            case "Y": usage = Y; return true;
            case "Z": usage = Z; return true;
            case "RX": usage = RX; return true;
            case "RY": usage = RY; return true;
            case "RZ": usage = RZ; return true;
            case "SL0": case "SLIDER": case "SLIDER0": usage = SL0; return true;
            case "SL1": case "DIAL": case "SLIDER1": usage = SL1; return true;
            case "NONE": case "": usage = 0; return true;
            default: usage = 0; return false;
        }
    }

    public static string Name(uint usage) => usage switch
    {
        X => "X", Y => "Y", Z => "Z", RX => "RX", RY => "RY", RZ => "RZ",
        SL0 => "SL0", SL1 => "SL1", WHL => "WHL", POV => "POV",
        0 => "none",
        _ => $"0x{usage:X2}",
    };
}

// ---------------------------------------------------------------------------
// Force feedback types. These mirror vJoy's vjoyinterface.h exactly; do not
// reorder fields.
// ---------------------------------------------------------------------------

public enum FfbEffectType
{
    None = 0,
    Constant = 1,
    Ramp = 2,
    Square = 3,
    Sine = 4,
    Triangle = 5,
    SawtoothUp = 6,
    SawtoothDown = 7,
    Spring = 8,
    Damper = 9,
    Inertia = 10,
    Friction = 11,
    Custom = 12,
}

public enum FfbPacketType
{
    SetEffect = 0x01,
    SetEnvelope = 0x02,
    SetCondition = 0x03,
    SetPeriodic = 0x04,
    SetConstantForce = 0x05,
    SetRampForce = 0x06,
    SetCustomForceData = 0x07,
    DownloadForceSample = 0x08,
    EffectOperation = 0x0A,
    BlockFree = 0x0B,
    DeviceControl = 0x0C,
    DeviceGain = 0x0D,
    SetCustomForce = 0x0E,

    // Feature reports are offset by 0x10 by vJoy.
    CreateNewEffect = 0x01 + 0x10,
    BlockLoad = 0x02 + 0x10,
    PidPool = 0x03 + 0x10,
    PidState = 0x04 + 0x10,
}

public enum FfbOp
{
    Start = 1,
    SoloStart = 2,
    Stop = 3,
}

public enum FfbCtrl
{
    EnableActuators = 1,
    DisableActuators = 2,
    StopAll = 3,
    DeviceReset = 4,
    DevicePause = 5,
    DeviceContinue = 6,
}

[StructLayout(LayoutKind.Sequential)]
public struct FfbEffReport
{
    public byte EffectBlockIndex;
    public FfbEffectType EffectType;   // 4-byte enum
    public ushort Duration;            // ms, 0xFFFF == infinite
    public ushort TriggerRepeatInterval;
    public ushort SamplePeriod;
    public ushort StartDelay;          // ms (added in vJoy 2.2)
    public byte Gain;                  // 0..255
    public byte TriggerButton;
    public byte AxesEnabledDirection;  // added in vJoy 2.2
    public int Polar;                  // BOOL: direction is polar (else cartesian)
    public ushort Direction;           // polar: 0x0000..0x7FFF maps to 0..360 degrees / cartesian: X (two's complement)
    public ushort DirY;                // cartesian: Y (two's complement)
}

[StructLayout(LayoutKind.Sequential)]
public struct FfbEffConstant
{
    public byte EffectBlockIndex;
    public int Magnitude;              // -10000..10000
}

[StructLayout(LayoutKind.Sequential)]
public struct FfbEffRamp
{
    public byte EffectBlockIndex;
    public int Start;                  // -10000..10000
    public int End;                    // -10000..10000
}

[StructLayout(LayoutKind.Sequential)]
public struct FfbEffOp
{
    public byte EffectBlockIndex;
    public FfbOp EffectOp;             // 4-byte enum
    public byte LoopCount;
}

[StructLayout(LayoutKind.Sequential)]
public struct FfbEffPeriod
{
    public byte EffectBlockIndex;
    public uint Magnitude;             // 0..10000
    public int Offset;                 // -10000..10000
    public uint Phase;                 // 0..35999 (hundredths of a degree)
    public uint Period;                // ms
}

[StructLayout(LayoutKind.Sequential)]
public struct FfbEffCond
{
    public byte EffectBlockIndex;
    public int IsY;                    // BOOL: these parameters apply to the Y axis
    public int CenterPointOffset;      // -10000..10000
    public int PosCoeff;               // -10000..10000
    public int NegCoeff;               // -10000..10000
    public uint PosSatur;              // 0..10000
    public uint NegSatur;              // 0..10000
    public int DeadBand;               // 0..1000
}

[StructLayout(LayoutKind.Sequential)]
public struct FfbEffEnvelope
{
    public byte EffectBlockIndex;
    public uint AttackLevel;           // 0..10000
    public uint FadeLevel;             // 0..10000
    public uint AttackTime;            // ms
    public uint FadeTime;              // ms
}

[UnmanagedFunctionPointer(CallingConvention.StdCall)]
public delegate void FfbGenCallback(IntPtr ffbData, IntPtr userData);

/// <summary>
/// P/Invoke surface for vJoyInterface.dll (vJoy 2.1.9.x and 2.2.x).
/// All exports are __cdecl. Everything here is x64-only: load the DLL from
/// the vJoy x64 directory.
/// </summary>
public static class VJoy
{
    public const string Dll = "vJoyInterface.dll";
    public const int AxisMax = 0x7FFF;

    static VJoy()
    {
        NativeLibrary.SetDllImportResolver(typeof(VJoy).Assembly, Resolve);
    }

    /// <summary>Force the static constructor to run before any P/Invoke.</summary>
    public static void EnsureResolverInstalled() { }

    private static IntPtr Resolve(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? path)
    {
        if (!libraryName.Equals(Dll, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        foreach (var candidate in CandidatePaths())
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                return handle;
        }
        // Fall back to the default probing logic (PATH, application directory).
        return IntPtr.Zero;
    }

    /// <summary>Where vJoyInterface.dll may live, in priority order.</summary>
    public static IEnumerable<string> CandidatePaths()
    {
        var appDir = AppContext.BaseDirectory;
        yield return Path.Combine(appDir, Dll);
        yield return Path.Combine(appDir, "x64", Dll);

        var installed = InstallLocationFromRegistry();
        if (installed is not null)
        {
            yield return Path.Combine(installed, "x64", Dll);
            yield return Path.Combine(installed, Dll);
        }

        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            if (string.IsNullOrEmpty(root)) continue;
            yield return Path.Combine(root, "vJoy", "x64", Dll);
            yield return Path.Combine(root, "vJoy", Dll);
        }
    }

    public static string? InstallLocationFromRegistry()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8E31F76F-74C3-47F1-9550-E041EEDC5FBB}_is1")
                                ?? hklm.OpenSubKey(@"SOFTWARE\vJoy");
                var value = key?.GetValue("InstallLocation") as string
                            ?? key?.GetValue("InstallLocation64") as string;
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim().Trim('"');
            }
            catch
            {
                // Registry layout varies between vJoy builds; probing the well-known
                // Program Files paths is the fallback.
            }
        }
        return null;
    }

    // ----- general -----------------------------------------------------------

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern short GetvJoyVersion();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool vJoyEnabled();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GetvJoyProductString();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GetvJoyManufacturerString();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GetvJoySerialNumberString();

    public static string ProductString => Marshal.PtrToStringUni(GetvJoyProductString()) ?? "";
    public static string ManufacturerString => Marshal.PtrToStringUni(GetvJoyManufacturerString()) ?? "";
    public static string SerialNumberString => Marshal.PtrToStringUni(GetvJoySerialNumberString()) ?? "";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DriverMatch(ref ushort dllVer, ref ushort drvVer);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool vJoyFfbCap([MarshalAs(UnmanagedType.Bool)] out bool supported);

    // ----- device -------------------------------------------------------------

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern VjdStat GetVJDStatus(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AcquireVJD(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void RelinquishVJD(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ResetVJD(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetVJDButtonNumber(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetVJDDiscPovNumber(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetVJDContPovNumber(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetVJDAxisExist(uint rID, uint axis);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetVJDAxisMax(uint rID, uint axis, out int max);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetVJDAxisMin(uint rID, uint axis, out int min);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetAxis(int value, uint rID, uint axis);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetBtn([MarshalAs(UnmanagedType.Bool)] bool value, uint rID, byte nBtn);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetDiscPov(int value, uint rID, byte nPov);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetContPov(uint value, uint rID, byte nPov);

    // ----- force feedback -----------------------------------------------------

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FfbRegisterGenCB(FfbGenCallback cb, IntPtr data);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsDeviceFfb(uint rID);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsDeviceFfbEffect(uint rID, uint effect);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_DeviceID(IntPtr packet, out int deviceId);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_Type(IntPtr packet, out FfbPacketType type);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_EBI(IntPtr packet, out int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_Eff_Report(IntPtr packet, out FfbEffReport effect);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_Eff_Constant(IntPtr packet, out FfbEffConstant effect);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_Eff_Ramp(IntPtr packet, out FfbEffRamp effect);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_EffOp(IntPtr packet, out FfbEffOp operation);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_DevCtrl(IntPtr packet, out FfbCtrl control);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_Eff_Period(IntPtr packet, out FfbEffPeriod effect);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_Eff_Cond(IntPtr packet, out FfbEffCond condition);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_DevGain(IntPtr packet, out byte gain);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_Eff_Envlp(IntPtr packet, out FfbEffEnvelope envelope);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint Ffb_h_EffNew(IntPtr packet, out FfbEffectType effect);

    public const uint FfbOk = 0; // ERROR_SUCCESS

    public static string FormatVersion(short version)
        => $"{(version >> 8) & 0xF}.{(version >> 4) & 0xF}.{version & 0xF}";
}
