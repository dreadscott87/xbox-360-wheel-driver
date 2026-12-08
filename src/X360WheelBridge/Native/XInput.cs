using System.Runtime.InteropServices;

namespace X360WheelBridge.Native;

[Flags]
public enum XInputButton : ushort
{
    DPadUp = 0x0001,
    DPadDown = 0x0002,
    DPadLeft = 0x0004,
    DPadRight = 0x0008,
    Start = 0x0010,
    Back = 0x0020,
    LeftThumb = 0x0040,
    RightThumb = 0x0080,
    LeftShoulder = 0x0100,
    RightShoulder = 0x0200,
    Guide = 0x0400,          // only reported by XInputGetStateEx (ordinal 100)
    A = 0x1000,
    B = 0x2000,
    X = 0x4000,
    Y = 0x8000,
}

public enum XInputSubType : byte
{
    Unknown = 0x00,
    Gamepad = 0x01,
    Wheel = 0x02,
    ArcadeStick = 0x03,
    FlightStick = 0x04,
    DancePad = 0x05,
    Guitar = 0x06,
    GuitarAlternate = 0x07,
    DrumKit = 0x08,
    GuitarBass = 0x0B,
    ArcadePad = 0x13,
}

[StructLayout(LayoutKind.Sequential)]
public struct XInputGamepad
{
    public ushort wButtons;
    public byte bLeftTrigger;
    public byte bRightTrigger;
    public short sThumbLX;
    public short sThumbLY;
    public short sThumbRX;
    public short sThumbRY;

    public bool IsDown(XInputButton b) => (wButtons & (ushort)b) != 0;
}

[StructLayout(LayoutKind.Sequential)]
public struct XInputState
{
    public uint dwPacketNumber;
    public XInputGamepad Gamepad;
}

[StructLayout(LayoutKind.Sequential)]
public struct XInputVibration
{
    public ushort wLeftMotorSpeed;
    public ushort wRightMotorSpeed;
}

[StructLayout(LayoutKind.Sequential)]
public struct XInputCapabilities
{
    public byte Type;
    public byte SubType;
    public ushort Flags;
    public XInputGamepad Gamepad;
    public XInputVibration Vibration;
}

[StructLayout(LayoutKind.Sequential)]
public struct XInputBatteryInformation
{
    public byte BatteryType;
    public byte BatteryLevel;
}

/// <summary>
/// Thin XInput 1.4 wrapper. XInput 1.4 ships in the box on Windows 8 and later,
/// which includes every currently supported build of Windows 10/11, so there is
/// no redistributable to install.
/// </summary>
public static class XInput
{
    public const int MaxUsers = 4;
    public const uint ErrorSuccess = 0;
    public const uint ErrorDeviceNotConnected = 1167;

    private const string Dll = "xinput1_4.dll";

    [DllImport(Dll, EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(uint dwUserIndex, out XInputState pState);

    [DllImport(Dll, EntryPoint = "XInputSetState")]
    private static extern uint XInputSetState(uint dwUserIndex, ref XInputVibration pVibration);

    [DllImport(Dll, EntryPoint = "XInputGetCapabilities")]
    private static extern uint XInputGetCapabilities(uint dwUserIndex, uint dwFlags, out XInputCapabilities pCapabilities);

    [DllImport(Dll, EntryPoint = "XInputGetBatteryInformation")]
    private static extern uint XInputGetBatteryInformation(uint dwUserIndex, byte devType, out XInputBatteryInformation pBatteryInformation);

    // XInputGetStateEx is exported by ordinal 100 only. It is identical to
    // XInputGetState except that it also reports the Guide button (0x0400).
    private delegate uint GetStateExDelegate(uint dwUserIndex, out XInputState pState);

    private static readonly GetStateExDelegate? GetStateEx = ResolveGetStateEx();

    public static bool HasGuideButtonSupport => GetStateEx is not null;

    private static GetStateExDelegate? ResolveGetStateEx()
    {
        try
        {
            if (!NativeLibrary.TryLoad(Dll, out var handle))
                return null;
            // Ordinal 100. NativeLibrary has no ordinal overload, so go through GetProcAddress.
            var proc = GetProcAddress(handle, (IntPtr)100);
            return proc == IntPtr.Zero
                ? null
                : Marshal.GetDelegateForFunctionPointer<GetStateExDelegate>(proc);
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, IntPtr ordinal);

    public static bool TryGetState(int userIndex, out XInputState state)
    {
        uint result = GetStateEx is not null
            ? GetStateEx((uint)userIndex, out state)
            : XInputGetState((uint)userIndex, out state);
        return result == ErrorSuccess;
    }

    public static bool TryGetCapabilities(int userIndex, out XInputCapabilities caps)
        => XInputGetCapabilities((uint)userIndex, 0, out caps) == ErrorSuccess;

    public static bool TryGetBattery(int userIndex, out XInputBatteryInformation battery)
        => XInputGetBatteryInformation((uint)userIndex, 0, out battery) == ErrorSuccess;

    /// <summary>Sets both motors. Values are 0..65535.</summary>
    public static bool SetVibration(int userIndex, ushort left, ushort right)
    {
        var v = new XInputVibration { wLeftMotorSpeed = left, wRightMotorSpeed = right };
        return XInputSetState((uint)userIndex, ref v) == ErrorSuccess;
    }

    public static string DescribeBattery(XInputBatteryInformation b) => b.BatteryType switch
    {
        0 => "disconnected",
        1 => "wired (no battery)",
        2 => "alkaline: " + BatteryLevel(b.BatteryLevel),
        3 => "rechargeable: " + BatteryLevel(b.BatteryLevel),
        _ => "unknown",
    };

    private static string BatteryLevel(byte level) => level switch
    {
        0 => "empty",
        1 => "low",
        2 => "medium",
        3 => "full",
        _ => "unknown",
    };
}
