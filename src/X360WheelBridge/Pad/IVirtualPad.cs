namespace X360WheelBridge.VirtualPad;

/// <summary>
/// A virtual Xbox 360 controller. The ViGEm implementation is the only code
/// that touches the ViGEmBus client library, so everything else (and the
/// tests) works without the driver.
/// </summary>
public interface IVirtualPad : IDisposable
{
    /// <summary>Sends one report. May throw if the bus has gone away.</summary>
    void Submit(in PadReport report);

    /// <summary>
    /// Rumble a game sent to the virtual controller: (large motor, small
    /// motor), 0-255 each. Raised on a driver callback thread.
    /// </summary>
    event Action<byte, byte>? Rumble;

    /// <summary>
    /// Every feedback notification as it arrives: (large motor, small motor,
    /// LED number). Raised on a driver callback thread, repeats included.
    /// </summary>
    event Action<byte, byte, byte>? Feedback;

    /// <summary>Which XInput slot the virtual controller got (0-3), or -1 if unknown.</summary>
    int UserIndex { get; }
}
