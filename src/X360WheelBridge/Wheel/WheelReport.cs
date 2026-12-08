using X360WheelBridge.Native;

namespace X360WheelBridge.Wheel;

/// <summary>
/// One sample of the wheel's controls, in the raw units the hardware reports.
/// Both backends normalise to this shape, so everything downstream is
/// transport-independent.
/// </summary>
public struct WheelReport
{
    /// <summary>Steering, -32768 (full left) to 32767 (full right).</summary>
    public short Steering;

    /// <summary>Brake pedal, 0-255 (the left trigger channel).</summary>
    public byte Brake;

    /// <summary>Accelerator pedal, 0-255 (the right trigger channel).</summary>
    public byte Accelerator;

    /// <summary>Buttons, using the XInput bit layout.</summary>
    public ushort Buttons;

    /// <summary>Increments whenever the hardware sends a new sample.</summary>
    public uint Sequence;

    public bool IsDown(XInputButton b) => (Buttons & (ushort)b) != 0;

    /// <summary>Steering as -1.0 (full left) to +1.0 (full right).</summary>
    public double SteeringNormalized => Steering < 0 ? Steering / 32768.0 : Steering / 32767.0;
}

/// <summary>A source of wheel input and a sink for force output.</summary>
public interface IWheelBackend : IDisposable
{
    string Name { get; }

    /// <summary>Human-readable description of what was opened.</summary>
    string Description { get; }

    bool IsConnected { get; }

    /// <summary>True if this backend can send arbitrary output packets.</summary>
    bool SupportsRawOutput { get; }

    /// <summary>Latest sample. False if the wheel is not currently reporting.</summary>
    bool TryRead(out WheelReport report);

    /// <summary>
    /// Applies a signed torque, -1 (full left) to +1 (full right), using the
    /// configured output mapping.
    /// </summary>
    void SetForce(double torque);

    /// <summary>
    /// Sends the two 8-bit force channels directly, bypassing the torque
    /// mapping. Used by the diagnostics commands.
    /// </summary>
    void SetForceChannels(byte left, byte right);

    /// <summary>Sends one raw output packet. Raw backend only.</summary>
    void SendRawPacket(ReadOnlySpan<byte> packet);

    /// <summary>Drops all force output.</summary>
    void StopForce();
}
