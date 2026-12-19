namespace X360WheelBridge.Telemetry;

/// <summary>A gear change between forward gears, in raw gears (2 = 1st).</summary>
public readonly record struct GearShift(int From, int To)
{
    public bool Up => To > From;

    /// <summary>For the log: "kick up g3→g4" (display gears).</summary>
    public string LogText => $"kick {(Up ? "up" : "down")} g{From - 1}\u2192g{To - 1}";
}

/// <summary>
/// What the bridge does with telemetry: gear shifts (for the shift kick, so
/// automatic gearboxes get it too), and the optional rev-limit buzz and kerb
/// rumble. Pure; the run loop feeds it the current sample each tick.
/// </summary>
public sealed class TelemetryEffects
{
    private readonly TelemetryConfig _config;
    private int _lastGear = -1;

    public TelemetryEffects(TelemetryConfig config) => _config = config;

    /// <summary>True while a provider reports gears: the paddle-based kick is suppressed then.</summary>
    public bool ReportsGears { get; private set; }

    public long Shifts { get; private set; }

    /// <summary>
    /// One tick with the current sample (null = no telemetry). The shift
    /// when the gear changed between two forward gears (both raw gear 2 or
    /// more), up or down; into or out of neutral or reverse is not one.
    /// </summary>
    public GearShift? Update(TelemetrySample? sample)
    {
        if (sample is null)
        {
            ReportsGears = false;
            _lastGear = -1;
            return null;
        }
        ReportsGears = _config.GearShifts;
        int gear = sample.Gear, last = _lastGear;
        _lastGear = gear;
        if (last >= 2 && gear >= 2 && gear != last && _config.GearShifts)
        {
            Shifts++;
            return new GearShift(last, gear);
        }
        return null;
    }

    /// <summary>Small-motor level 0-255: the rev buzz and kerb rumble (when on), the louder wins.</summary>
    public static byte Rumble(TelemetrySample? s, TelemetryConfig config)
    {
        if (s is null)
            return 0;
        double level = 0;
        if (config.RevBuzz && s.MaxRpm > 0)
        {
            double from = config.RevBuzzFrom;
            double u = Math.Clamp((s.Rpm / (double)s.MaxRpm - from) / Math.Max(1 - from, 1e-6), 0, 1);
            level = Math.Max(level, u * config.RevBuzzLevel);
        }
        if (config.KerbRumble)
            level = Math.Max(level, Math.Clamp(s.KerbVibration, 0, 1) * config.KerbRumbleLevel);
        return (byte)Math.Clamp(Math.Round(level), 0, 255);
    }

    /// <summary>For the status line: "tel evo g4 6200rpm | ".</summary>
    public static string StatusText(string provider, TelemetrySample s) =>
        $"tel {provider} g{s.GearText} {s.Rpm}rpm | ";
}
