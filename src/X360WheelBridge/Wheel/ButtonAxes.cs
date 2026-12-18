using X360WheelBridge.Native;
using X360WheelBridge.VirtualPad;

namespace X360WheelBridge.Wheel;

/// <summary>One Input.ButtonAxes entry: a wheel button driving a vJoy axis.</summary>
public readonly record struct ButtonAxisMapping(string Button, ushort Bits, uint Usage)
{
    public override string ToString() => $"{Button} -> {HidUsage.Name(Usage)}";
}

/// <summary>
/// Input.ButtonAxes: buttons that also drive an axis, for games whose
/// handbrake or clutch binding accepts only an axis (Assetto Corsa EVO). The
/// button still goes to vJoy and the virtual pad as a button too.
/// </summary>
public static class ButtonAxes
{
    /// <summary>
    /// Parses the config map (button name -> axis name; button names as in
    /// Pad.Buttons, case-insensitive). Entries that do not parse are left
    /// out and described in <paramref name="problems"/>.
    /// </summary>
    public static List<ButtonAxisMapping> Resolve(IDictionary<string, string>? map, out List<string> problems)
    {
        problems = new List<string>();
        var result = new List<ButtonAxisMapping>();
        if (map is null)
            return result;

        foreach (var (button, axis) in map)
        {
            if (!PadMapper.ButtonNames.TryGetValue(button.Trim(), out ushort bits))
            {
                problems.Add($"'{button}' is not a button name (use A, B, X, Y, LB, RB, Back, Start, Guide, LS, RS, DPad)");
                continue;
            }
            if (!HidUsage.TryParse(axis ?? "", out uint usage) || usage == 0)
            {
                problems.Add($"'{axis}' (for {button}) is not an axis name (use X, Y, Z, RX, RY, RZ, SL0, SL1)");
                continue;
            }
            if (result.Exists(m => m.Usage == usage))
            {
                problems.Add($"{HidUsage.Name(usage)} is mapped to more than one button; only the first is used");
                continue;
            }
            string canonical = PadMapper.ButtonNames.Keys.First(k => k.Equals(button.Trim(), StringComparison.OrdinalIgnoreCase));
            result.Add(new ButtonAxisMapping(canonical, bits, usage));
        }
        return result;
    }

    public static string Describe(IEnumerable<ButtonAxisMapping> mappings, int rampMs)
    {
        var list = mappings.Select(m => m.ToString()).ToList();
        if (list.Count == 0)
            return "none";
        return string.Join(", ", list) + (rampMs > 0 ? $" (ramp {rampMs} ms)" : "");
    }
}

/// <summary>
/// The axis level of one button-axis: 1 while held, 0 when released,
/// moving linearly over <c>rampMs</c> (0 = instant) in both directions.
/// </summary>
public sealed class ButtonAxisRamp
{
    private readonly double _rampMs;
    private double _lastMs = double.NaN;

    public ButtonAxisRamp(double rampMs) => _rampMs = Math.Max(0, rampMs);

    /// <summary>0 (released) to 1 (fully pulled).</summary>
    public double Value { get; private set; }

    public double Update(bool held, double nowMs)
    {
        double target = held ? 1.0 : 0.0;
        if (_rampMs <= 0)
        {
            Value = target;
        }
        else
        {
            double dt = double.IsNaN(_lastMs) ? 0 : Math.Max(0, nowMs - _lastMs);
            double step = dt / _rampMs;
            Value = Value + Math.Clamp(target - Value, -step, step);
        }
        _lastMs = nowMs;
        return Value;
    }

    /// <summary>Straight back to released (wheel gone).</summary>
    public void Reset()
    {
        Value = 0;
        _lastMs = double.NaN;
    }
}
