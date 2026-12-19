using X360WheelBridge.Wheel;

namespace X360WheelBridge.Ffb;

/// <summary>
/// Ffb.Mode = Hybrid: splits the game's force into a centring spring that the
/// wheel plays itself (no loop delay) and a residual that goes through the
/// constant-force path as before.
/// </summary>
/// <remarks>
/// Why: the game's centring force reaches the rim through wheel -> radio ->
/// PC -> game -> PC -> radio -> wheel. With EVO's stiffness (about k = 4:
/// full force at a quarter lock) that delay turns centring into a 5 Hz limit
/// cycle, and no damper small enough to drive through can stop it. A spring
/// played by the wheel from its own position has no delay, so it can be as
/// stiff as the game asks without looping.
///
/// Per FFB tick:
/// 1. Fit tau = -k (theta - theta0) online (<see cref="CentringModel"/>),
///    from theta delayed by Ffb.HybridFitLagMs (the game answers a position
///    it saw a little earlier) and both signals low-passed alike at 3 Hz,
///    which keeps the quasi-static law and drops the loop's own wobble.
/// 2. An accepted fit, smoothed, becomes the on-wheel spring: coefficient
///    k x Ffb.HybridSpringGain (capped at 7F), centre theta0. Published at
///    most 25 times a second and only on a change of 2 counts or more (or a
///    smaller one that has stood for 200 ms), to keep the radio quiet.
///    The coefficient also stiffens with the offset from the centre
///    (Ffb.HybridProgressive, Exp, Ref) and with the game's force level
///    (Ffb.HybridLoadGain), smoothed over ~80 ms; still capped at 7F.
/// 3. The spring fades out over 400 ms only when no game effect has played
///    for 250 ms, or the game's force has been about zero for
///    Ffb.HybridIdleMs (1.5 s) without a break (pits, menus). A lull while
///    driving (braking on a straight: the force hovers near zero) holds the
///    last fit, its k and centre and the load level, and keeps the spring;
///    on hardware the old fade on the 1 Hz envelope toggled the spring
///    127 -> 0 -> 127 within 2 s under braking and made the rim wobble.
///    "About zero" has hysteresis: below HybridFadeBelow, and back above 1.5x
///    it. The published coefficient moves at most Ffb.HybridSpringSlew
///    counts a second (300), so it never steps.
/// 4. Residual: the game torque minus the share of it the published spring
///    is expected to produce, low-passed at Ffb.HybridResidualHz and
///    scaled by Ffb.HybridResidualGain. It still carries cornering load that
///    the spring's centre does not, kerbs and slides.
/// 5. With Ffb.HybridLimitSum the residual is clamped so spring + constant
///    stays within one effect's full scale: how the wheel sums effects, and
///    whether it clips or wraps past 127, is not known (PROTOCOL.md 4.0.10).
///
/// Assumption, unverified: the wheel's spring is linear like DirectInput's,
/// coefficient 7F giving full force at full lock offset, and centre 7F at
/// full right lock. If the spring is stiffer than that, lower
/// Ffb.HybridSpringGain.
/// </remarks>
public sealed class HybridForce
{
    private const double FitFilterHz = 3.0;
    private const double ModelSmoothingHz = 2.0;
    private const double EnvelopeHz = 1.0;
    private const double FadeMs = 400.0;
    private const double PublishIntervalMs = 40.0;   // 25 Hz
    private const double SmallChangeHoldMs = 200.0;
    private const int SignificantCounts = 2;
    private const double MultiplierSmoothingHz = 2.0;   // time constant ~80 ms
    private const double InactiveAfterMs = 250.0;       // no game effect this long = out of the car
    private const double QuietExitFactor = 1.5;         // hysteresis on "about zero"
    private const double SettleAfterQuietMs = 300.0;    // the 3 Hz fit filters recover before fitting again

    private readonly FfbConfig _config;
    private readonly CentringModel _model;
    private readonly (double Ms, double Theta)[] _history = new (double, double)[64];
    private int _historyCount, _historyHead;

    private bool _started;
    private double _fitTheta, _fitTau, _envelope, _fade;
    private bool _haveModel;
    private double _k, _theta0;
    private double _residual, _output;
    private double _offset, _multiplier = 1, _publishedScale;
    private double _lastPublishMs = double.NegativeInfinity;
    private double _pendingSinceMs = double.NaN;
    private bool _quiet = true;
    private double _quietMs, _inactiveMs, _settleMs, _coeffCounts;

    public HybridForce(FfbConfig config)
    {
        _config = config;
        _model = new CentringModel(config.HybridWindowMs);
    }

    /// <summary>The spring the wheel should play now, or null for none.</summary>
    public ConditionBlock? Spring { get; private set; }

    public CentringModel Model => _model;

    /// <summary>Smoothed model in use (0 until a fit has been accepted).</summary>
    public double K => _haveModel ? _k : 0;
    public double Theta0 => _haveModel ? _theta0 : 0;
    public double Fade => _fade;

    /// <summary>Fit: the game's force is about zero right now (with hysteresis); the fit is held.</summary>
    public bool Quiet => _quiet;

    /// <summary>Fit: out of the car (no effect for 250 ms, or force ~0 for HybridIdleMs): the spring fades.</summary>
    public bool Idle { get; private set; } = true;
    /// <summary>Constant-force output of the last tick (after gain, filter and the sum limit).</summary>
    public double Residual => _output;
    public sbyte SpringCoefficient => Spring?.RightCoeff ?? 0;

    /// <summary>
    /// Effective spring coefficient wanted now, before the 7F cap:
    /// k x HybridSpringGain x the smoothed progressive and load factors x fade.
    /// </summary>
    public double KEff => K * _config.HybridSpringGain * _multiplier * _fade;

    /// <summary>Steering offset from the fitted centre, |theta - theta0|.</summary>
    public double Offset => _offset;

    /// <summary>
    /// Stiffening with the offset d from the centre:
    /// 1 + HybridProgressive x (d / HybridProgressiveRef) ^ HybridProgressiveExp.
    /// The wheel's spring is linear, so the curve is made by re-sending its
    /// coefficient as the rim turns.
    /// </summary>
    public static double ProgressiveFactor(double offset, FfbConfig config)
    {
        if (config.HybridProgressive <= 0)
            return 1;
        double x = Math.Abs(offset) / Math.Max(config.HybridProgressiveRef, 1e-3);
        return 1 + config.HybridProgressive * Math.Pow(x, config.HybridProgressiveExp);
    }

    /// <summary>Stiffening with the game's smoothed force level (0..1): 1 + HybridLoadGain x load.</summary>
    public static double LoadFactor(double load, FfbConfig config) =>
        1 + config.HybridLoadGain * Math.Clamp(load, 0, 1);

    public void Reset()
    {
        _model.Reset();
        _historyCount = _historyHead = 0;
        _started = _haveModel = false;
        _fitTheta = _fitTau = _envelope = _fade = 0;
        _k = _theta0 = _residual = _output = 0;
        _offset = _publishedScale = 0;
        _multiplier = 1;
        _quiet = Idle = true;
        _quietMs = _inactiveMs = _settleMs = _coeffCounts = 0;
        _trackLoad = _ks = _centre = _tau = 0;
        _trackStarted = false;
        Spring = null;
        _lastPublishMs = double.NegativeInfinity;
        _pendingSinceMs = double.NaN;
    }

    /// <summary>
    /// One FFB tick. <paramref name="tau"/>: the game's torque in the wheel's
    /// frame (+ = rim right = + position), after InvertForce and gains.
    /// <paramref name="gameActive"/>: any game effect is playing. Returns the
    /// constant force to send.
    /// </summary>
    public double Update(double tau, double theta, bool gameActive, double dt, double nowMs)
    {
        if (SafetyTrip is not null)
            return Fallback(tau);
        double output = _config.HybridStyle == HybridStyle.Track
            ? UpdateTrack(tau, theta, gameActive, dt, nowMs)
            : UpdateFit(tau, theta, gameActive, dt, nowMs);
        if (CheckRunaway(theta, tau, nowMs))
            return Fallback(tau);
        return output;
    }

    // ---- Runaway guard -------------------------------------------------------

    private double _lockSinceMs = double.NaN;

    /// <summary>
    /// Set once the runaway guard has tripped: the spring is off and the
    /// game's force goes through the constant effect (Direct) for the rest
    /// of the session. <see cref="Reset"/> does not clear it.
    /// </summary>
    public string? SafetyTrip { get; private set; }

    private double Fallback(double tau)
    {
        Spring = null;
        _output = Math.Clamp(tau, -1, 1);
        return _output;
    }

    /// <summary>
    /// Trips when, near a lock (|theta| > 0.9), the spring by our model
    /// pushes outward, or (Track only) the rim sits at the lock for
    /// Ffb.SpringRunawayMs while the game asks the other way. Hardware once drove the rim to
    /// full left lock and held it there, under a spring that should have
    /// pushed right: the wheel's spring or its centre byte did not do what
    /// the model says (PROTOCOL.md 4.0.10).
    /// </summary>
    private bool CheckRunaway(double theta, double tau, double nowMs)
    {
        if (_config.SpringRunawayMs <= 0 || Spring is null)
        {
            _lockSinceMs = double.NaN;
            return false;
        }
        if (Math.Abs(theta) <= 0.9)
        {
            _lockSinceMs = double.NaN;
            return false;
        }
        double spring = SpringForce(Spring, theta, _config);
        if (spring * theta > 0 && Math.Abs(spring) > 0.1 && tau * theta <= 0)
        {
            SafetyTrip = $"at steering {theta:+0.00;-0.00} the spring ({Spring}) pushes outward ({spring:+0.00;-0.00})";
            return true;
        }
        // Rim held at the lock against the game: only a runaway in Track,
        // whose centre follows the rim. In Fit the centre stays put, so this
        // is just the driver holding full lock against the centring force
        // (it tripped Fit for a whole EVO session on hardware).
        if (_config.HybridStyle == HybridStyle.Track && tau * theta < 0 && Math.Abs(tau) > _config.HybridFadeBelow)
        {
            if (double.IsNaN(_lockSinceMs))
                _lockSinceMs = nowMs;
            else if (nowMs - _lockSinceMs >= _config.SpringRunawayMs)
            {
                SafetyTrip = $"the rim has sat at {theta:+0.00;-0.00} for {nowMs - _lockSinceMs:0} ms while the game asks " +
                             $"{(tau > 0 ? "right" : "left")} ({tau:+0.00;-0.00}), spring {Spring}";
                return true;
            }
        }
        else
        {
            _lockSinceMs = double.NaN;
        }
        return false;
    }

    private double UpdateFit(double tau, double theta, bool gameActive, double dt, double nowMs)
    {
        Remember(nowMs, theta);
        double lagged = ThetaAt(nowMs - _config.HybridFitLagMs);
        if (!_started)
        {
            _fitTheta = lagged;
            _fitTau = tau;
            _started = true;
        }
        _fitTheta = FfbEngine.LowPass(_fitTheta, lagged, FitFilterHz, dt);
        _fitTau = FfbEngine.LowPass(_fitTau, tau, FitFilterHz, dt);

        // "About zero", with hysteresis, and how long it has lasted.
        double small = _config.HybridFadeBelow;
        double abs = Math.Abs(tau);
        if (_quiet ? abs >= small * QuietExitFactor : abs < small)
        {
            _quiet = !_quiet;
            if (!_quiet)
                _settleMs = SettleAfterQuietMs;
        }
        double ms = dt * 1000.0;
        _quietMs = _quiet ? _quietMs + ms : 0;
        _inactiveMs = gameActive ? 0 : _inactiveMs + ms;
        _settleMs = Math.Max(_settleMs - ms, 0);
        bool inactive = _inactiveMs >= InactiveAfterMs;
        if (Idle ? !inactive && !_quiet : inactive || _quietMs >= _config.HybridIdleMs)
            Idle = !Idle;

        // The load level follows the force only while there is one: a lull
        // holds it, menus and pits let it decay.
        if (!_quiet || Idle)
            _envelope = FfbEngine.LowPass(_envelope, Idle ? 0 : abs, EnvelopeHz, dt);

        bool forcePresent = gameActive && !_quiet && _settleMs <= 0 && _envelope >= small;
        if (inactive)
        {
            // Out of the car: start the next session's model from scratch.
            _model.Reset();
            _haveModel = false;
        }
        else if (forcePresent)
        {
            _model.Add(_fitTheta, _fitTau, dt);
            if (_model.Accepted)
            {
                if (!_haveModel)
                {
                    _k = _model.K;
                    _theta0 = _model.Theta0;
                    _haveModel = true;
                }
                else
                {
                    _k = FfbEngine.LowPass(_k, _model.K, ModelSmoothingHz, dt);
                    _theta0 = FfbEngine.LowPass(_theta0, _model.Theta0, ModelSmoothingHz, dt);
                }
            }
        }

        // Fade: only out of the car, ramped over FadeMs.
        double fadeTarget = !Idle && _haveModel ? 1 : 0;
        double step = dt * 1000.0 / FadeMs;
        _fade += Math.Clamp(fadeTarget - _fade, -step, step);

        // Progressive and load stiffening, smoothed over ~80 ms so the
        // coefficient glides instead of stepping.
        _offset = Math.Abs(theta - Theta0);
        double multiplier = ProgressiveFactor(_offset, _config) * LoadFactor(_envelope, _config);
        _multiplier = FfbEngine.LowPass(_multiplier, multiplier, MultiplierSmoothingHz, dt);

        // The coefficient glides at most HybridSpringSlew counts a second.
        double target = Math.Min(KEff, 1.0) * 127.0;
        double slew = _config.HybridSpringSlew > 0 ? _config.HybridSpringSlew * dt : double.PositiveInfinity;
        _coeffCounts += Math.Clamp(target - _coeffCounts, -slew, slew);

        Publish(nowMs);

        // What the published spring is expected to produce, in the wheel's
        // frame, and the share of the game's torque it stands for: the
        // spring over its gain and stiffening at publish time. The extra
        // stiffness from the curve is meant to be felt, so it is not taken
        // back out of the residual.
        double spring = SpringForce(Spring, theta, _config);
        double covered = _publishedScale > 0 ? spring / _publishedScale : 0;
        double residual = tau - covered;
        _residual = _config.HybridResidualHz > 0
            ? FfbEngine.LowPass(_residual, residual, _config.HybridResidualHz, dt)
            : residual;
        double output = _residual * _config.HybridResidualGain;
        if (_config.HybridLimitSum)
            output = Math.Clamp(output, -1 - spring, 1 - spring);
        _output = Math.Clamp(output, -1, 1);
        return _output;
    }

    // ---- Track style -------------------------------------------------------

    private const double TrackLoadHz = 1.06;   // time constant ~150 ms for the load behind k_s
    private double _trackLoad, _ks, _centre, _tau;
    private bool _trackStarted;

    /// <summary>Track: largest interval between spring blocks, set by the runner (50 Hz, 25 after rejects).</summary>
    public double TrackPublishIntervalMs { get; set; } = 20.0;

    /// <summary>Track: stiffness in use, 0..1 (1 = 7F).</summary>
    public double Ks => _ks;

    /// <summary>Track: spring centre chosen on the last tick, -1..1.</summary>
    public double Centre => _centre;

    /// <summary>The game torque of the last tick, in the wheel's frame.</summary>
    public double Tau => _tau;

    /// <summary>Track stiffness for a smoothed load |tau| (0..1): base + load gain x load, capped at 1.</summary>
    public static double TrackStiffness(double load, FfbConfig config) =>
        Math.Clamp(config.HybridTrackBase + config.HybridTrackLoadGain * Math.Clamp(load, 0, 1), 0, 1);

    /// <summary>
    /// Track centre: c = theta + tau / k_s, clamped to +-1, so that the
    /// spring's force at theta, -k_s (theta - c), is the game's tau. Below
    /// <paramref name="small"/> the torque is ramped to zero (c = theta: no
    /// pull), continuously, from half of it.
    /// </summary>
    public static double TrackCentre(double theta, double tau, double ks, double small)
    {
        if (ks <= 0)
            return Math.Clamp(theta, -1, 1);
        double half = small / 2;
        double weight = half <= 0 ? 1 : Math.Clamp((Math.Abs(tau) - half) / half, 0, 1);
        return Math.Clamp(theta + tau * weight / ks, -1, 1);
    }

    /// <summary>
    /// Track: a linear spring whose centre is moved every tick so that, at
    /// the rim's position, it gives exactly the game's torque. Any movement
    /// away from that position meets the wheel's own restoring force at
    /// once, with no loop delay. Stiffness is base + load x |tau|.
    /// </summary>
    private double UpdateTrack(double tau, double theta, bool gameActive, double dt, double nowMs)
    {
        if (!gameActive)
            tau = 0;   // menus: base weight, no pull
        _tau = tau;
        if (!_trackStarted)
        {
            _trackLoad = Math.Abs(tau);
            _trackStarted = true;
        }
        _trackLoad = FfbEngine.LowPass(_trackLoad, Math.Abs(tau), TrackLoadHz, dt);
        _ks = TrackStiffness(_trackLoad, _config);
        _centre = TrackCentre(theta, tau, _ks, _config.HybridFadeBelow);
        _fade = 1;
        _offset = Math.Abs(theta - _centre);

        sbyte c = WheelProtocol.ToSigned(_ks);
        ConditionBlock? want = c <= 0 ? null : SpringBlock(c, _centre, _config.HybridSpringSaturation, _config);
        if (want != Spring && nowMs - _lastPublishMs >= TrackPublishIntervalMs - 0.5)
        {
            Spring = want;   // any change of 1 count or more
            _lastPublishMs = nowMs;
        }

        // Optional fast detail through the constant: what the published
        // spring does not give at this position, high-passed by nothing but
        // the gain (default 0: no constant force at all).
        double spring = SpringForce(Spring, theta, _config);
        double output = (tau - spring) * _config.HybridTrackResidualGain;
        if (_config.HybridLimitSum)
            output = Math.Clamp(output, -1 - spring, 1 - spring);
        _output = Math.Clamp(output, -1, 1);
        return _output;
    }

    private void Publish(double nowMs)
    {
        sbyte c = (sbyte)Math.Clamp((int)Math.Round(_coeffCounts), 0, 127);
        ConditionBlock? want = c <= 0 ? null : SpringBlock(c, _theta0, _config.HybridSpringSaturation, _config);

        if (want == Spring)
        {
            _pendingSinceMs = double.NaN;
            return;
        }
        if (nowMs - _lastPublishMs < PublishIntervalMs)
            return;

        bool significant = want is null || Spring is null
            || Math.Abs(want.Value.RightCoeff - Spring.Value.RightCoeff) >= SignificantCounts
            || Math.Abs(want.Value.Center - Spring.Value.Center) >= SignificantCounts;
        if (!significant)
        {
            if (double.IsNaN(_pendingSinceMs))
                _pendingSinceMs = nowMs;
            if (nowMs - _pendingSinceMs < SmallChangeHoldMs)
                return;
        }
        Spring = want;
        _publishedScale = _config.HybridSpringGain * _multiplier;
        _lastPublishMs = nowMs;
        _pendingSinceMs = double.NaN;
    }

    /// <summary>
    /// Steering position (-1..1, + = right) to the spring's centre byte: the
    /// single conversion everything uses (Track, Fit, the spring bench
    /// command). round(centre x Ffb.SpringCentreSign x Ffb.SpringCentreScale
    /// x 127), clamped to +-127, after adding Ffb.SpringCentreTrim (centrecheck). Sign +1 and scale 1 are the assumption that
    /// centre 7F is full right lock; set them from the bench once measured.
    /// </summary>
    public static sbyte CentreToByte(double centre, FfbConfig? config = null)
    {
        double sign = config is null ? 1 : config.SpringCentreSign;
        double scale = config is null ? 1 : config.SpringCentreScale;
        double trim = config is null ? 0 : config.SpringCentreTrim;
        return WheelProtocol.ToSigned(Math.Clamp((centre + trim) * sign * scale, -1, 1));
    }

    /// <summary>The inverse of <see cref="CentreToByte"/>: where the wheel's spring centre is, in steering units.</summary>
    public static double ByteToCentre(sbyte b, FfbConfig? config = null)
    {
        double sign = config is null ? 1 : config.SpringCentreSign;
        double scale = config is null ? 1 : config.SpringCentreScale;
        double trim = config is null ? 0 : config.SpringCentreTrim;
        return b / 127.0 / (sign * scale) - trim;
    }

    /// <summary>The on-wheel spring block for coefficient byte <paramref name="c"/> centred at <paramref name="centre"/>.</summary>
    public static ConditionBlock SpringBlock(sbyte c, double centre, double saturation, FfbConfig? config = null)
    {
        sbyte sat = WheelProtocol.ToSigned(Math.Clamp(saturation, 0, 1));
        return new ConditionBlock(CentreToByte(centre, config), c, c, sat, sat, 0);
    }

    /// <summary>
    /// The spring's expected force at <paramref name="theta"/> (+ = rim
    /// right), on the assumed DirectInput-like scale: -c (theta - centre),
    /// capped at the saturation.
    /// </summary>
    public static double SpringForce(ConditionBlock? block, double theta, FfbConfig? config = null)
    {
        if (block is not { } b)
            return 0;
        double offset = theta - ByteToCentre(b.Center, config);
        double coeff = (offset >= 0 ? b.RightCoeff : b.LeftCoeff) / 127.0;
        double sat = (offset >= 0 ? b.RightSat : b.LeftSat) / 127.0;
        return Math.Clamp(-coeff * offset, -sat, sat);
    }

    private void Remember(double ms, double theta)
    {
        _history[_historyHead] = (ms, theta);
        _historyHead = (_historyHead + 1) % _history.Length;
        if (_historyCount < _history.Length)
            _historyCount++;
    }

    /// <summary>The newest remembered position at or before <paramref name="ms"/>, else the oldest.</summary>
    private double ThetaAt(double ms)
    {
        double oldest = 0;
        for (int i = 1; i <= _historyCount; i++)
        {
            var (t, theta) = _history[(_historyHead - i + _history.Length) % _history.Length];
            if (t <= ms)
                return theta;
            oldest = theta;
        }
        return oldest;
    }
}
