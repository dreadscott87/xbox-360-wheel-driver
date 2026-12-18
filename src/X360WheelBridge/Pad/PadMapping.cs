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

    /// <summary>Names accepted in Pad.Buttons, and the bits each one stands for.</summary>
    public static readonly IReadOnlyDictionary<string, ushort> ButtonNames =
        new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["A"] = (ushort)XInputButton.A,
            ["B"] = (ushort)XInputButton.B,
            ["X"] = (ushort)XInputButton.X,
            ["Y"] = (ushort)XInputButton.Y,
            ["LB"] = (ushort)XInputButton.LeftShoulder,
            ["RB"] = (ushort)XInputButton.RightShoulder,
            ["Back"] = (ushort)XInputButton.Back,
            ["Start"] = (ushort)XInputButton.Start,
            ["Guide"] = (ushort)XInputButton.Guide,
            ["LS"] = (ushort)XInputButton.LeftThumb,
            ["RS"] = (ushort)XInputButton.RightThumb,
            ["DPad"] = (ushort)(XInputButton.DPadUp | XInputButton.DPadDown | XInputButton.DPadLeft | XInputButton.DPadRight),
        };

    /// <summary>
    /// MenuOnly's default: enough to drive a menu (confirm, back, the menu
    /// buttons, the D-pad) without doubling up in-car controls. The paddles
    /// (LB/RB) are left out on purpose: bound to gears on vJoy, they also hit
    /// a game's gamepad layout (AC EVO: RB changes camera and menu tab).
    /// </summary>
    public static readonly string[] MenuOnlyDefaultButtons = { "A", "B", "Back", "Start", "DPad" };

    /// <summary>
    /// The bits Pad.Buttons lets through. <paramref name="names"/> null (not
    /// set): MenuOnly uses <see cref="MenuOnlyDefaultButtons"/>, Full passes
    /// every button. Unknown names are returned in <paramref name="unknown"/>
    /// and ignored.
    /// </summary>
    public static ushort ButtonMask(IEnumerable<string>? names, PadMode mode, out List<string> unknown)
    {
        unknown = new List<string>();
        if (names is null)
        {
            if (mode == PadMode.Full)
                return AllButtons;
            names = MenuOnlyDefaultButtons;
        }

        ushort mask = 0;
        foreach (string name in names)
        {
            if (ButtonNames.TryGetValue(name.Trim(), out ushort bits))
                mask |= bits;
            else
                unknown.Add(name);
        }
        return mask;
    }

    /// <summary>Names of the buttons in a mask, for the run header.</summary>
    public static string DescribeMask(ushort mask) =>
        mask == AllButtons ? "all buttons"
        : mask == 0 ? "no buttons"
        : string.Join(", ", ButtonNames.Where(kv => (mask & kv.Value) == kv.Value).Select(kv => kv.Key));

    /// <param name="report">The (debounced) wheel report.</param>
    /// <param name="mode">Off gives <see cref="PadReport.Neutral"/>; MenuOnly keeps stick and triggers neutral.</param>
    /// <param name="enabled">False (toggled off at runtime) gives <see cref="PadReport.Neutral"/>.</param>
    /// <param name="hideChord">Drop Back and Start while both are held (the toggle chord in progress).</param>
    /// <param name="buttonMask">Buttons passed to the pad (<see cref="ButtonMask"/>); the rest stay released.</param>
    public static PadReport Map(in WheelReport report, PadMode mode, bool enabled, bool hideChord,
        ushort buttonMask = AllButtons)
    {
        if (mode == PadMode.Off || !enabled)
            return PadReport.Neutral;

        // The wheel reports buttons in XInput order already: a 1:1 copy.
        ushort buttons = (ushort)(report.Buttons & AllButtons);
        if (hideChord && (buttons & ToggleChord) == ToggleChord)
            buttons = (ushort)(buttons & ~ToggleChord);
        // After the chord check, which reads the wheel's own buttons: the
        // toggle works even if Back or Start is not passed to the pad.
        buttons = (ushort)(buttons & buttonMask);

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
