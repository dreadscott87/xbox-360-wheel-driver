namespace X360WheelBridge.Wheel;

/// <summary>Deadzone, saturation and curve shaping for the analogue controls.</summary>
public static class AxisShaping
{
    /// <summary>
    /// Shapes a bipolar axis (-1..1) with a centre deadzone, a saturation
    /// point, and a curve. The result still spans the full -1..1 range.
    /// </summary>
    public static double ShapeBipolar(double value, SteeringConfig config)
    {
        value = Math.Clamp(value, -1.0, 1.0);
        if (config.Invert)
            value = -value;

        double sign = Math.Sign(value);
        double magnitude = Math.Abs(value);

        double deadzone = config.DeadzonePercent / 100.0;
        double saturation = config.SaturationPercent / 100.0;

        if (magnitude <= deadzone)
            return 0;

        double span = Math.Max(1e-6, saturation - deadzone);
        magnitude = Math.Clamp((magnitude - deadzone) / span, 0.0, 1.0);

        if (Math.Abs(config.Linearity - 1.0) > 1e-6)
            magnitude = Math.Pow(magnitude, config.Linearity);

        return sign * magnitude;
    }

    /// <summary>Shapes a unipolar pedal (0..1).</summary>
    public static double ShapeUnipolar(double value, PedalConfig config)
    {
        value = Math.Clamp(value, 0.0, 1.0);
        if (config.Invert)
            value = 1.0 - value;

        double deadzone = config.DeadzonePercent / 100.0;
        double saturation = config.SaturationPercent / 100.0;

        if (value <= deadzone)
            return 0;

        double span = Math.Max(1e-6, saturation - deadzone);
        return Math.Clamp((value - deadzone) / span, 0.0, 1.0);
    }

    /// <summary>Maps -1..1 onto a vJoy axis range.</summary>
    public static int ToAxisBipolar(double value, int min, int max)
    {
        double t = (Math.Clamp(value, -1.0, 1.0) + 1.0) * 0.5;
        return (int)Math.Round(min + t * (max - min));
    }

    /// <summary>Maps 0..1 onto a vJoy axis range.</summary>
    public static int ToAxisUnipolar(double value, int min, int max)
        => (int)Math.Round(min + Math.Clamp(value, 0.0, 1.0) * (max - min));

    /// <summary>
    /// Exponential moving average, applied per sample. <paramref name="factor"/>
    /// is 0 (no smoothing) to 0.95 (heavy).
    /// </summary>
    public static double Smooth(double previous, double current, double factor)
        => factor <= 0 ? current : previous * factor + current * (1.0 - factor);
}
