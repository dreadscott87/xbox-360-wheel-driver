using X360WheelBridge.Native;

namespace X360WheelBridge.Ffb;

/// <summary>
/// One PID effect block. Parameters are stored normalised: magnitudes are
/// -1..1 (vJoy hands them over as -10000..10000), times are milliseconds.
/// </summary>
public sealed class FfbEffectState
{
    public bool Allocated;
    public FfbEffectType Type = FfbEffectType.None;

    /// <summary>
    /// The type was guessed from a parameter report because the effect report
    /// was never seen (bridge restarted under a running game).
    /// </summary>
    public bool Inferred;
    /// <summary>Playing only because it was inferred (no Start seen).</summary>
    public bool AutoPlayed;

    /// <summary>Effect duration in ms, or -1 for infinite.</summary>
    public double DurationMs = -1;

    /// <summary>Per-effect gain, 0..1.</summary>
    public double Gain = 1.0;

    public bool Polar = true;
    public byte Direction;      // polar: 0x00..0xFF over 0..360 degrees
    public sbyte DirX;          // cartesian
    public sbyte DirY;

    // Envelope
    public bool HasEnvelope;
    public double AttackLevel;  // 0..1
    public double FadeLevel;    // 0..1
    public double AttackTimeMs;
    public double FadeTimeMs;

    // Constant force
    public double ConstantMagnitude;   // -1..1

    // Ramp force
    public double RampStart;           // -1..1
    public double RampEnd;             // -1..1

    // Periodic
    public double PeriodicMagnitude;   // 0..1 (amplitude)
    public double PeriodicOffset;      // -1..1
    public double PeriodicPhaseDeg;    // 0..360
    public double PeriodicPeriodMs = 100;

    // Condition (spring / damper / inertia / friction)
    public bool HasCondition;
    public double CenterOffset;        // -1..1
    public double PosCoeff;            // -1..1
    public double NegCoeff;            // -1..1
    public double PosSaturation = 1.0; // 0..1
    public double NegSaturation = 1.0; // 0..1
    public double DeadBand;            // 0..1

    // Playback
    public bool Playing;
    public double StartTimeMs;
    public int Iterations = 1;

    public void Reset()
    {
        Allocated = false;
        Inferred = false;
        AutoPlayed = false;
        Playing = false;
        Type = FfbEffectType.None;
        DurationMs = -1;
        Gain = 1.0;
        Polar = true;
        Direction = 0;
        DirX = 0;
        DirY = 0;
        HasEnvelope = false;
        AttackLevel = FadeLevel = AttackTimeMs = FadeTimeMs = 0;
        ConstantMagnitude = 0;
        RampStart = RampEnd = 0;
        PeriodicMagnitude = 0;
        PeriodicOffset = 0;
        PeriodicPhaseDeg = 0;
        PeriodicPeriodMs = 100;
        HasCondition = false;
        CenterOffset = PosCoeff = NegCoeff = DeadBand = 0;
        PosSaturation = NegSaturation = 1.0;
        Iterations = 1;
        StartTimeMs = 0;
    }

    public bool IsCondition => Type is FfbEffectType.Spring or FfbEffectType.Damper
        or FfbEffectType.Inertia or FfbEffectType.Friction;

    public bool IsPeriodic => Type is FfbEffectType.Square or FfbEffectType.Sine
        or FfbEffectType.Triangle or FfbEffectType.SawtoothUp or FfbEffectType.SawtoothDown;

    /// <summary>
    /// Component of this effect's direction along the wheel (X) axis, -1..1.
    /// </summary>
    /// <remarks>
    /// A wheel is a one-axis device, so a direction that points straight up or
    /// down carries no usable information. Games express "left" and "right" in
    /// two incompatible ways: some use polar 90/270 degrees (the documented
    /// convention, where sine gives the X component), others use polar 0/180
    /// and let the magnitude sign do the work. Falling back to the cosine sign
    /// when the sine is ~0 handles both without a configuration switch.
    /// </remarks>
    public double DirectionX()
    {
        if (!Polar)
        {
            if (DirX == 0)
                return 1.0;
            return Math.Clamp(DirX / 127.0, -1.0, 1.0);
        }

        double radians = Direction * (360.0 / 255.0) * Math.PI / 180.0;
        double x = Math.Sin(radians);
        if (Math.Abs(x) < 0.05)
            return Math.Cos(radians) >= 0 ? 1.0 : -1.0;
        return x;
    }

    /// <summary>Envelope multiplier at <paramref name="tMs"/> ms into playback.</summary>
    public double Envelope(double tMs)
    {
        if (!HasEnvelope)
            return 1.0;

        if (AttackTimeMs > 0 && tMs < AttackTimeMs)
            return AttackLevel + (1.0 - AttackLevel) * (tMs / AttackTimeMs);

        if (DurationMs > 0 && FadeTimeMs > 0)
        {
            double fadeStart = DurationMs - FadeTimeMs;
            if (tMs > fadeStart)
            {
                double k = Math.Clamp((tMs - fadeStart) / FadeTimeMs, 0.0, 1.0);
                return 1.0 + (FadeLevel - 1.0) * k;
            }
        }

        return 1.0;
    }

    /// <summary>Total playback length in ms, or -1 if it never ends.</summary>
    public double TotalDurationMs => DurationMs < 0 ? -1 : DurationMs * Math.Max(1, Iterations);
}
