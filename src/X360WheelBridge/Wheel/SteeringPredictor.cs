namespace X360WheelBridge.Wheel;

/// <summary>
/// Input.SteerLeadMs: the steering the game is given is where the rim will
/// be shortly, θ + v·T, rather than where it was last reported.
/// </summary>
/// <remarks>
/// Why: the game computes its force from the steering it read, and that
/// force reaches the rim tens of milliseconds later (radio, the bridge, the
/// game's own frame). A centring force that late pushes on a rim that has
/// already moved on, which feeds the oscillation. Feeding the game a
/// prediction cancels part of that delay and so adds phase margin.
///
/// v comes from an alpha-beta tracker on the reported position: one update
/// per new report, using the real time between reports. The wheel only
/// reports on change, so after 60 ms without a report the rim is taken as
/// stopped and v decays. The position itself is passed through unfiltered;
/// only the lead term uses the tracker. The lead is limited to
/// <see cref="MaxLead"/> of the range (default 0.08, was 0.15: a quick dab looked large to the game and the force spiked), so a flick cannot make
/// the vJoy axis jump, and the result is clamped to ±1.
/// </remarks>
public sealed class SteeringPredictor
{
    private const double Alpha = 0.6;
    private const double Beta = 0.25;
    private const double StationaryAfterMs = 60;

    private double _x, _v, _lastMs = double.NaN;

    public SteeringPredictor(double leadMs, double maxLead = 0.08)
    {
        LeadMs = Math.Max(leadMs, 0);
        MaxLead = Math.Max(maxLead, 0);
    }

    public double LeadMs { get; }
    public double MaxLead { get; }

    /// <summary>Tracked velocity, position units per second.</summary>
    public double Velocity => _v;

    /// <summary>The last lead added, for diagnostics.</summary>
    public double Lead { get; private set; }

    public void Reset()
    {
        _x = _v = Lead = 0;
        _lastMs = double.NaN;
    }

    /// <summary>
    /// One call per loop tick. <paramref name="newReport"/>: the position is
    /// from a report not seen before. Returns the steering to give the game.
    /// </summary>
    public double Update(double position, double nowMs, bool newReport)
    {
        if (LeadMs <= 0)
            return position;

        if (newReport)
        {
            if (double.IsNaN(_lastMs) || nowMs - _lastMs > 200)
            {
                _x = position;
                _v = 0;
            }
            else
            {
                double dt = (nowMs - _lastMs) / 1000.0;
                if (dt > 1e-4)
                {
                    double predicted = _x + _v * dt;
                    double residual = position - predicted;
                    _x = predicted + Alpha * residual;
                    _v += Beta / dt * residual;
                }
            }
            _lastMs = nowMs;
        }
        else if (!double.IsNaN(_lastMs) && nowMs - _lastMs > StationaryAfterMs)
        {
            _v *= 0.6;   // no report: the rim is not moving
            _x = position;
        }

        Lead = Math.Clamp(_v * LeadMs / 1000.0, -MaxLead, MaxLead);
        return Math.Clamp(position + Lead, -1.0, 1.0);
    }
}

/// <summary>
/// Input.SteerCurve / SteerCurveMix: the steering response the game sees,
/// out = (1 − m)·x + m·sign(x)·|x|^curve. Above 1 it softens the centre
/// (lower gain around straight ahead, where a quick in-game ratio drives the
/// loop) and still reaches full lock at ±1. Applied to the vJoy steering
/// only, after the lead; the force path keeps the raw rim position.
/// </summary>
public static class SteeringCurve
{
    public static double Apply(double x, double curve, double mix)
    {
        x = Math.Clamp(x, -1.0, 1.0);
        if (curve == 1.0 || mix <= 0)
            return x;
        double curved = Math.Sign(x) * Math.Pow(Math.Abs(x), curve);
        return (1 - mix) * x + mix * curved;
    }

    /// <summary>Slope at the centre relative to linear (1 = unchanged).</summary>
    public static double CentreGain(double curve, double mix) =>
        curve > 1.0 ? 1 - mix : curve == 1.0 ? 1 : double.PositiveInfinity;
}
