namespace X360WheelBridge.Ffb;

/// <summary>
/// Online fit of the game's quasi-static centring law, tau = -k (theta - theta0),
/// from recent (steering position, game torque) samples.
/// </summary>
/// <remarks>
/// Exponentially weighted least squares on a straight line tau = a + b theta,
/// kept as five decaying sums. That is recursive least squares with a
/// forgetting factor, written out for two parameters, without the covariance
/// matrix that winds up when the input stops moving: here the spread of
/// theta is visible directly, and a window with too little of it is simply
/// not accepted. Each sample's weight falls by e every <see cref="WindowMs"/>.
///
/// k = -b and theta0 = a / k. A fit is accepted only when it is sensible:
/// the steering moved enough in the window to say anything (spread), the
/// line explains a fair share of the torque (R squared), k is positive (a
/// negative k is an anti-spring, which on the wheel would push to the lock)
/// and below <see cref="MaxK"/>, and theta0 lies within half lock.
/// </remarks>
public sealed class CentringModel
{
    public double WindowMs { get; }
    public double MinSpread { get; init; } = 0.01;
    public double MinRSquared { get; init; } = 0.3;
    public double MinK { get; init; } = 0.05;
    public double MaxK { get; init; } = 20.0;
    public double MaxTheta0 { get; init; } = 0.5;

    private double _w, _sx, _sy, _sxx, _sxy, _syy;

    public CentringModel(double windowMs = 400) => WindowMs = Math.Max(windowMs, 10);

    /// <summary>True when the last <see cref="Add"/> left a fit that passed every check.</summary>
    public bool Accepted { get; private set; }

    /// <summary>Centring stiffness of the last fit (accepted or not), torque per unit of position.</summary>
    public double K { get; private set; }

    /// <summary>Centre of the last fit, -1..1 of lock.</summary>
    public double Theta0 { get; private set; }

    /// <summary>Standard deviation of the steering position in the window.</summary>
    public double Spread { get; private set; }

    public double RSquared { get; private set; }

    /// <summary>Why the last fit was not accepted, or null.</summary>
    public string? Rejection { get; private set; } = "no samples";

    public void Reset()
    {
        _w = _sx = _sy = _sxx = _sxy = _syy = 0;
        Accepted = false;
        K = Theta0 = Spread = RSquared = 0;
        Rejection = "no samples";
    }

    /// <summary>Adds one sample, <paramref name="dtSeconds"/> after the previous one, and refits.</summary>
    public void Add(double theta, double tau, double dtSeconds)
    {
        double decay = Math.Exp(-Math.Max(dtSeconds, 0) * 1000.0 / WindowMs);
        _w = _w * decay + 1;
        _sx = _sx * decay + theta;
        _sy = _sy * decay + tau;
        _sxx = _sxx * decay + theta * theta;
        _sxy = _sxy * decay + theta * tau;
        _syy = _syy * decay + tau * tau;
        Fit();
    }

    private void Fit()
    {
        Accepted = false;
        if (_w < 3)
        {
            Rejection = "too few samples";
            return;
        }
        double mx = _sx / _w, my = _sy / _w;
        double vx = Math.Max(_sxx / _w - mx * mx, 0);
        double vy = Math.Max(_syy / _w - my * my, 0);
        double cxy = _sxy / _w - mx * my;
        Spread = Math.Sqrt(vx);
        if (Spread < MinSpread)
        {
            Rejection = "steering too still";
            return;
        }
        double b = cxy / vx;
        double a = my - b * mx;
        K = -b;
        Theta0 = Math.Abs(K) > 1e-9 ? a / K : 0;
        RSquared = vy > 1e-12 ? cxy * cxy / (vx * vy) : 0;

        if (K < MinK)
            Rejection = K <= 0 ? "not a centring force (k <= 0)" : "k too small";
        else if (K > MaxK)
            Rejection = "k too large";
        else if (Math.Abs(Theta0) > MaxTheta0)
            Rejection = "centre out of range";
        else if (RSquared < MinRSquared)
            Rejection = "poor fit";
        else
        {
            Rejection = null;
            Accepted = true;
        }
    }

    /// <summary>The fitted law at <paramref name="theta"/>.</summary>
    public double Predict(double theta) => -K * (theta - Theta0);
}
