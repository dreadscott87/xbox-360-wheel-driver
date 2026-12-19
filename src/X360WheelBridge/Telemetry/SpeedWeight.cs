namespace X360WheelBridge.Telemetry;

/// <summary>
/// Speed-sensitive weight, like power steering: with telemetry speed, the
/// Console spring's floor (ConsoleBase) and the on-wheel damper are scaled
/// by f = LowSpeedWeight + (1 - LowSpeedWeight) x smoothstep(SpeedLightKmh,
/// SpeedFullKmh, speed): LowSpeedWeight at a standstill, 1 from
/// SpeedFullKmh. Without telemetry f = 1 (unchanged). The damper scale goes
/// to the wheel only on a change of 0.05 or more, at most 5 times a second.
/// </summary>
public sealed class SpeedWeight
{
    public const double MinChange = 0.05;
    public const double MinIntervalMs = 200.0;

    private readonly TelemetryConfig _config;
    private double _lastPublishMs = double.NegativeInfinity;

    public SpeedWeight(TelemetryConfig config) => _config = config;

    /// <summary>The factor now (every tick).</summary>
    public double Factor { get; private set; } = 1.0;

    /// <summary>The damper scale last published (sent to the wheel).</summary>
    public double DamperScale { get; private set; } = 1.0;

    /// <summary>Speed of the last tick, or null without telemetry.</summary>
    public double? SpeedKmh { get; private set; }

    public static double Weight(double speedKmh, double lightKmh, double fullKmh, double low)
    {
        double u = fullKmh > lightKmh ? Math.Clamp((speedKmh - lightKmh) / (fullKmh - lightKmh), 0, 1) : speedKmh >= fullKmh ? 1 : 0;
        double s = u * u * (3 - 2 * u);
        low = Math.Clamp(low, 0, 1);
        return low + (1 - low) * s;
    }

    /// <summary>One tick with the telemetry speed (null = none). True when <see cref="DamperScale"/> changed.</summary>
    public bool Update(double? speedKmh, double nowMs)
    {
        SpeedKmh = _config.SpeedWeight ? speedKmh : null;
        Factor = SpeedKmh is { } v ? Weight(Math.Abs(v), _config.SpeedLightKmh, _config.SpeedFullKmh, _config.LowSpeedWeight) : 1.0;
        double change = Math.Abs(Factor - DamperScale);
        bool settle = Factor == 1.0 && DamperScale != 1.0;   // back to normal without a 0.05 step left
        if ((change >= MinChange || settle) && nowMs - _lastPublishMs >= MinIntervalMs)
        {
            DamperScale = Factor;
            _lastPublishMs = nowMs;
            return true;
        }
        return false;
    }

    /// <summary>For the status line: "spd 45 wt 0.71 | ".</summary>
    public static string StatusText(double speedKmh, double factor) => $"spd {speedKmh:0} wt {factor:0.00} | ";
}
