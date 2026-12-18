using X360WheelBridge.Native;
using X360WheelBridge.Wheel;

namespace X360WheelBridge.VirtualPad;

/// <summary>
/// One report for the virtual Xbox 360 controller. Buttons use the XInput /
/// XUSB bit layout (A 0x1000, B 0x2000, X 0x4000, Y 0x8000, LB 0x0100,
/// RB 0x0200, Back 0x0020, Start 0x0010, Guide 0x0400, D-pad 0x0001-0x0008,
/// thumb clicks 0x0040/0x0080), which is also the wheel's own layout.
/// </summary>
public readonly record struct PadReport(ushort Buttons, short LeftThumbX, byte LeftTrigger, byte RightTrigger)
{
    /// <summary>Nothing pressed, stick centred, triggers released.</summary>
    public static readonly PadReport Neutral = new(0, 0, 0, 0);
}

/// <summary>Wheel report to virtual-pad report. Pure, so it can be tested anywhere.</summary>
public static class PadMapper
{
    /// <summary>Every button bit the XUSB report defines (0x0800 is unused).</summary>
    public const ushort AllButtons = 0xF7FF;

    public const ushort ToggleChord = (ushort)(XInputButton.Back | XInputButton.Start);

    /// <param name="report">The (debounced) wheel report.</param>
    /// <param name="mode">Off gives <see cref="PadReport.Neutral"/>; MenuOnly keeps stick and triggers neutral.</param>
    /// <param name="enabled">False (toggled off at runtime) gives <see cref="PadReport.Neutral"/>.</param>
    /// <param name="hideChord">Drop Back and Start while both are held (the toggle chord in progress).</param>
    public static PadReport Map(in WheelReport report, PadMode mode, bool enabled, bool hideChord)
    {
        if (mode == PadMode.Off || !enabled)
            return PadReport.Neutral;

        // The wheel reports buttons in XInput order already: a 1:1 copy.
        ushort buttons = (ushort)(report.Buttons & AllButtons);
        if (hideChord && (buttons & ToggleChord) == ToggleChord)
            buttons = (ushort)(buttons & ~ToggleChord);

        if (mode == PadMode.MenuOnly)
            return new PadReport(buttons, 0, 0, 0);

        return new PadReport(buttons, report.Steering, report.Brake, report.Accelerator);
    }
}

/// <summary>
/// Back + Start held for a while toggles the virtual pad. Fires once per
/// hold; both buttons must be let go before it can fire again.
/// </summary>
public sealed class PadToggle
{
    private readonly double _holdMs;
    private double _heldSinceMs = double.NaN;
    private bool _firedThisHold;

    public PadToggle(double holdMs) => _holdMs = holdMs;

    /// <summary>Feed every tick; true exactly when the chord has just been held long enough.</summary>
    public bool Update(ushort buttons, double nowMs)
    {
        bool chord = (buttons & PadMapper.ToggleChord) == PadMapper.ToggleChord;
        if (!chord)
        {
            _heldSinceMs = double.NaN;
            _firedThisHold = false;
            return false;
        }
        if (double.IsNaN(_heldSinceMs))
            _heldSinceMs = nowMs;
        if (_firedThisHold || nowMs - _heldSinceMs < _holdMs)
            return false;
        _firedThisHold = true;
        return true;
    }
}
