using X360WheelBridge.Native;

namespace X360WheelBridge.Wheel;

/// <summary>
/// Wheel access through Windows' in-box XInput driver. No setup required, but
/// the only output channel is the pair of vibration motors.
/// </summary>
public sealed class XInputBackend : IWheelBackend
{
    private readonly ForceMapper _mapper;
    private readonly OutputThrottle _throttle;
    private int _userIndex;
    private bool _connected;

    private XInputBackend(int userIndex, string description, FfbConfig ffb)
    {
        _userIndex = userIndex;
        Description = description;
        _mapper = new ForceMapper(ffb);
        _throttle = new OutputThrottle(ffb.ResendIntervalMs);
        _connected = true;
    }

    public string Name => "XInput";
    public string Description { get; }
    public bool IsConnected => _connected;

    // XInput always returns the full current state, so connected means known.
    public WheelLinkState LinkState =>
        XInput.TryGetState(_userIndex, out _) ? WheelLinkState.Reporting : WheelLinkState.Disconnected;
    public bool SupportsRawOutput => false;
    public int UserIndex => _userIndex;

    /// <summary>
    /// Binds to a slot. <paramref name="preferredIndex"/> of -1 scans slots 0-3
    /// and takes the first connected device.
    /// </summary>
    public static XInputBackend? Open(int preferredIndex, bool requireWheelSubtype, FfbConfig ffb, out string error)
    {
        error = "";
        var candidates = preferredIndex >= 0
            ? new[] { preferredIndex }
            : Enumerable.Range(0, XInput.MaxUsers).ToArray();

        int sawDevice = -1;
        foreach (int index in candidates)
        {
            if (!XInput.TryGetState(index, out _))
                continue;

            sawDevice = index;
            XInput.TryGetCapabilities(index, out var caps);
            var subType = (XInputSubType)caps.SubType;

            if (requireWheelSubtype && subType != XInputSubType.Wheel)
                continue;

            string battery = XInput.TryGetBattery(index, out var b)
                ? XInput.DescribeBattery(b)
                : "unknown";

            return new XInputBackend(index,
                $"XInput slot {index}, subtype {subType} (0x{caps.SubType:X2}), battery {battery}", ffb);
        }

        error = sawDevice >= 0
            ? $"a device is connected on XInput slot {sawDevice}, but it does not report the wheel subtype. " +
              "Set RequireWheelSubtype to false to use it anyway."
            : "no XInput device is connected. Check that the receiver is plugged in and the wheel is bound to it " +
              "(press the receiver's connect button, then the wheel's).";
        return null;
    }

    public bool TryRead(out WheelReport report)
    {
        report = default;
        if (!XInput.TryGetState(_userIndex, out var state))
        {
            _connected = false;
            return false;
        }

        _connected = true;
        report.Steering = state.Gamepad.sThumbLX;
        report.Brake = state.Gamepad.bLeftTrigger;
        report.Accelerator = state.Gamepad.bRightTrigger;
        report.Buttons = state.Gamepad.wButtons;
        report.Sequence = state.dwPacketNumber;
        return true;
    }

    public void SetForce(double torque)
    {
        var (left, right) = _mapper.Map(torque);
        SetForceChannels(left, right);
    }

    public void SetForceChannels(byte left, byte right)
    {
        if (!_throttle.ShouldSend(left, right))
            return;

        // XInput takes 16-bit motor speeds; the hardware resolution is 8 bits,
        // so replicate the byte into both halves to reach full scale.
        ushort Scale(byte v) => (ushort)((v << 8) | v);
        XInput.SetVibration(_userIndex, Scale(left), Scale(right));
    }

    public void SendRawPacket(ReadOnlySpan<byte> packet)
        => throw new NotSupportedException(
            "The XInput backend cannot send raw packets. Switch Backend to \"Raw\" (see README: raw mode setup).");

    public void StopForce()
    {
        _throttle.Invalidate();
        _mapper.Reset();
        XInput.SetVibration(_userIndex, 0, 0);
    }

    public void Dispose() => StopForce();
}
