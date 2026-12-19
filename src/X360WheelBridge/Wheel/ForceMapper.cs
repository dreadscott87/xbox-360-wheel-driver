namespace X360WheelBridge.Wheel;

/// <summary>
/// Turns the engine's signed torque into the two 8-bit output channels the
/// wheel accepts, applying the min/max force window and the smoothing filter.
/// </summary>
public sealed class ForceMapper
{
    private readonly FfbConfig _config;
    private double _filtered;

    public ForceMapper(FfbConfig config) => _config = config;

    /// <summary>Last torque actually sent, after filtering and clamping.</summary>
    public double LastTorque { get; private set; }

    public void Reset()
    {
        _filtered = 0;
        LastTorque = 0;
    }

    /// <summary>
    /// Applies smoothing and the min/max force window to a torque (-1..1),
    /// returning the signed torque to output (-1..1, + = right).
    /// </summary>
    public double Shape(double torque)
    {
        torque = Math.Clamp(torque, -1.0, 1.0);

        double k = _config.OutputSmoothing;
        if (k > 0)
        {
            _filtered = _filtered * k + torque * (1.0 - k);
            torque = _filtered;
        }

        double magnitude = Math.Abs(torque);
        double max = _config.MaxForcePercent / 100.0;
        double min = _config.MinForcePercent / 100.0;

        if (magnitude > 1e-4)
        {
            // Rescale into the usable window rather than simply clamping, so
            // the whole input range still maps onto the whole output range.
            magnitude = min + magnitude * (max - min);
        }
        else
        {
            magnitude = 0;
        }

        magnitude = Math.Clamp(magnitude, 0.0, 1.0);
        LastTorque = Math.Sign(torque) * magnitude;
        return LastTorque;
    }

    /// <summary>Maps torque (-1..1) onto (left, right) channel bytes.</summary>
    public (byte Left, byte Right) Map(double torque)
    {
        double shaped = Shape(torque);
        double magnitude = Math.Abs(shaped);
        torque = shaped;

        byte level = (byte)Math.Round(magnitude * 255.0);
        bool positive = torque >= 0;

        (byte left, byte right) = _config.OutputMode switch
        {
            FfbOutputMode.Bidirectional => positive ? ((byte)0, level) : (level, (byte)0),
            FfbOutputMode.LeftMotorOnly => (level, (byte)0),
            FfbOutputMode.RightMotorOnly => ((byte)0, level),
            FfbOutputMode.BothMotors => (level, level),
            _ => (level, (byte)0),
        };

        return _config.SwapMotors ? (right, left) : (left, right);
    }
}
