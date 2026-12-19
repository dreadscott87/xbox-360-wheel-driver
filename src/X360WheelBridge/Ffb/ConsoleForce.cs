using X360WheelBridge.Wheel;

namespace X360WheelBridge.Ffb;

/// <summary>
/// Ffb.Mode = Console: what the Xbox 360 seems to have done. The game's force
/// sets only the strength of a centring spring the wheel plays itself; its
/// sign is ignored and no constant force goes out by default.
/// </summary>
/// <remarks>
/// Why: logging XamInputSetState in Forza Motorsport 2 under Xenia showed the
/// game never sends a direction. It sends two magnitudes (~30 a second) that
/// grow with cornering, all zero when stationary (XENIA-TRACE.md, PROTOCOL.md
/// 4.4). The console or wheel must have turned those into a centring force
/// on the wheel: a spring strength, with no loop delay, so it cannot wobble.
///
/// Per FFB tick:
/// 1. ks = ConsoleBase + ConsoleGain x LP(|tau|, ConsoleSmoothMs), clamped to
///    0..1. tau is the game's force after OverallGain; only |tau| is used.
///    With no game effect playing, ks ramps to ConsoleBase over 300 ms.
/// 2. Centre 0, or with ConsoleCentreTrackMs a slow trim toward where the rim
///    sits (clamped to +-0.25).
/// 3. Source Effect: an on-wheel spring (index 7), coefficient ks x 7F,
///    published on a change of 2 counts or more, at most 25 a second
///    (divided by Ffb.ConsoleSpringCount when the spring is stacked).
///    Source Autocentre: the wheel's own autocentre with device gain
///    0x40 | round(ks x 63), at most 10 a second, only on change. The device
///    gain scales every force on the wheel, the on-wheel damper and friction
///    included (PROTOCOL.md 4.0.2).
/// 4. Constant force: ConsoleDirectGain x the game's signed force high-passed
///    at <see cref="DirectHighPassHz"/> (kerbs, snaps). Default 0: none.
/// </remarks>
public sealed class ConsoleForce
{
    public const double IdleRampMs = 300.0;
    public const double EffectIntervalMs = 40.0;       // 25 a second
    public const int EffectMinCounts = 2;
    public const double AutocentreIntervalMs = 100.0;  // 10 a second
    public const double DirectHighPassHz = 3.0;
    public const double CentreTrimLimit = 0.25;
    public const double DirectMinCounts = 2;
    public const double DirectIntervalMs = 1000.0 / 60;
    public const double GainIntervalMs = 100.0;       // DeviceGain: 10 a second
    public const int GainHysteresisSteps = 2;          // DeviceGain: smaller steps wait GainSettleMs
    public const double GainSettleMs = 300.0;

    private readonly FfbConfig _config;
    private bool _started;
    private double _load, _ks, _centre, _lowTau, _output;
    private double _lastEffectMs = double.NegativeInfinity, _lastAutocentreMs = double.NegativeInfinity;
    private double _lastDirectMs = double.NegativeInfinity, _gainPendingSinceMs = double.NaN;

    public ConsoleForce(FfbConfig config)
    {
        _config = config;
        Scale = new LoadScale();
    }

    /// <summary>Ffb.ConsoleAutoGain: the learned high end of the game's load.</summary>
    public LoadScale Scale { get; }

    /// <summary>Spring strength now, 0..1.</summary>
    public double Ks => _ks;

    /// <summary>Smoothed |tau|.</summary>
    public double Load => _load;

    public double Centre => _centre;

    /// <summary>Constant force of the last tick.</summary>
    public double Output => _output;

    /// <summary>Source Effect: the spring the wheel should play, or null.</summary>
    public ConditionBlock? Spring { get; private set; }

    /// <summary>Source Autocentre: the device-control byte to send (0x40-0x7F), or null before the first.</summary>
    public byte? AutocentreGain { get; private set; }

    public void Reset()
    {
        _gainPendingSinceMs = double.NaN;
        _lastDirectMs = double.NegativeInfinity;
        _started = false;
        _load = _ks = _centre = _lowTau = _output = 0;
        Spring = null;
        AutocentreGain = null;
        _lastEffectMs = _lastAutocentreMs = double.NegativeInfinity;
    }

    /// <summary>ks for a smoothed load: base + gain x load, clamped to 0..1.</summary>
    public static double Stiffness(double load, FfbConfig config) =>
        Math.Clamp(config.ConsoleBase + config.ConsoleGain * Math.Abs(load), 0, 1);

    /// <summary>Device control byte for the autocentre strength: 0x40 | round(ks x 63).</summary>
    public static byte AutocentreByte(double ks) =>
        (byte)(0x40 | (int)Math.Round(Math.Clamp(ks, 0, 1) * 63));

    /// <summary>
    /// One FFB tick. <paramref name="tau"/>: the game's force (sign ignored
    /// for the spring). Returns the constant force to send.
    /// </summary>
    public double Update(double tau, double theta, bool gameActive, double dt, double nowMs)
    {
        double abs = Math.Abs(tau);
        if (!_started)
        {
            _started = true;
            _load = gameActive ? abs : 0;
            _ks = gameActive ? Stiffness(_load, _config) : _config.ConsoleBase;
            _lowTau = tau;
        }

        if (gameActive)
        {
            _load = Smooth(_load, abs, _config.ConsoleSmoothMs, dt);
            if (_config.ConsoleAutoGain)
            {
                // Learn the high end of the load only while driving.
                if (_load > _config.HybridFadeBelow)
                    Scale.Update(_load, dt);
                _ks = Scale.Stiffness(_load, _config.ConsoleBase);
            }
            else
            {
                _ks = Stiffness(_load, _config);
            }
        }
        else
        {
            // Menus: back to the base strength over 300 ms, no load memory.
            _load = 0;
            double step = dt * 1000.0 / IdleRampMs;
            _ks += Math.Clamp(Math.Clamp(_config.ConsoleBase, 0, 1) - _ks, -step, step);
        }

        if (_config.ConsoleCentreTrackMs > 0 && gameActive)
            _centre = Math.Clamp(Smooth(_centre, theta, _config.ConsoleCentreTrackMs, dt), -CentreTrimLimit, CentreTrimLimit);
        else if (_config.ConsoleCentreTrackMs <= 0)
            _centre = 0;

        PublishSpring(nowMs);

        // Optional detail: the signed force, high-passed. Held until it moves
        // by 2 counts and at most 60 times a second, to keep the radio quiet.
        _lowTau = FfbEngine.LowPass(_lowTau, tau, DirectHighPassHz, dt);
        double detail = Math.Clamp(gameActive ? (tau - _lowTau) * _config.ConsoleDirectGain : 0, -1, 1);
        bool toZero = detail == 0 && _output != 0;
        if ((toZero || Math.Abs(detail - _output) * 127 >= DirectMinCounts) && nowMs - _lastDirectMs >= DirectIntervalMs)
        {
            _output = detail;
            _lastDirectMs = nowMs;
        }
        return _output;
    }

    private void PublishSpring(double nowMs)
    {
        if (_config.ConsoleSpringSource == ConsoleSpringSource.DeviceGain)
        {
            // The springs stay at full strength (created once); the device
            // gain carries ks, never below ConsoleGainFloor.
            var full = HybridForce.SpringBlock(127, _centre, _config.HybridSpringSaturation, _config);
            if (Spring is null || Math.Abs(full.Center - Spring.Value.Center) >= EffectMinCounts)
                Spring = full;
            byte target = AutocentreByte(Math.Max(_ks, _config.ConsoleGainFloor));
            if (AutocentreGain is not { } sent)
            {
                AutocentreGain = target;
                _lastAutocentreMs = nowMs;
                return;
            }
            if (target == sent)
            {
                _gainPendingSinceMs = double.NaN;
                return;
            }
            if (nowMs - _lastAutocentreMs < GainIntervalMs)
                return;
            // Hysteresis: a 1-step wobble waits until it has stood GainSettleMs.
            if (Math.Abs(target - sent) < GainHysteresisSteps)
            {
                if (double.IsNaN(_gainPendingSinceMs))
                    _gainPendingSinceMs = nowMs;
                if (nowMs - _gainPendingSinceMs < GainSettleMs)
                    return;
            }
            AutocentreGain = target;
            _lastAutocentreMs = nowMs;
            _gainPendingSinceMs = double.NaN;
            return;
        }

        if (_config.ConsoleSpringSource == ConsoleSpringSource.Autocentre)
        {
            Spring = null;
            byte b = AutocentreByte(_ks);
            if (b != AutocentreGain && nowMs - _lastAutocentreMs >= AutocentreIntervalMs)
            {
                AutocentreGain = b;
                _lastAutocentreMs = nowMs;
            }
            return;
        }

        sbyte c = WheelProtocol.ToSigned(_ks);
        ConditionBlock? want = c <= 0 ? null : HybridForce.SpringBlock(c, _centre, _config.HybridSpringSaturation, _config);
        // With copies (Ffb.ConsoleSpringCount) each update costs one block per
        // copy, so the rate is divided by the count.
        if (want == Spring || nowMs - _lastEffectMs < EffectIntervalMs * Math.Max(_config.ConsoleSpringCount, 1))
            return;
        bool significant = want is null || Spring is null
            || Math.Abs(want.Value.RightCoeff - Spring.Value.RightCoeff) >= EffectMinCounts
            || Math.Abs(want.Value.Center - Spring.Value.Center) >= EffectMinCounts;
        if (!significant)
            return;
        Spring = want;
        _lastEffectMs = nowMs;
    }

    /// <summary>For the status line: "cons ks 0.62 src effect p95 0.42 gain 2.4 | ".</summary>
    public static string StatusText(double ks, ConsoleSpringSource source, LoadScale? scale = null) =>
        $"cons ks {ks:0.00} src {source.ToString().ToLowerInvariant()} " +
        (scale is null ? "" : $"p95 {scale.P95:0.00} gain {scale.Gain:0.0} ") + "| ";

    /// <summary>One-pole smoothing with time constant <paramref name="ms"/> (0 = none).</summary>
    private static double Smooth(double previous, double input, double ms, double dt)
    {
        if (ms <= 0)
            return input;
        double alpha = 1.0 - Math.Exp(-dt * 1000.0 / ms);
        return previous + (input - previous) * alpha;
    }
}

/// <summary>
/// Ffb.ConsoleAutoGain: learns the high end of a game's smoothed |force|
/// (about its 95th percentile) so that it maps to full spring strength, with
/// no tuning per game or car.
/// </summary>
/// <remarks>
/// Fast attack, slow release: above the estimate it rises with a 1 s time
/// constant (a new peak is taken quickly, a single spike only partly);
/// below, it decays toward the load with a 5 minute half-life of driving.
/// After <see cref="Relearn"/> (a new effect set: a new car or session) the
/// first minute learns faster (0.5 s attack, 20 s half-life). The estimate is
/// held between 0.25 and 1.25, i.e. an effective gain of 0.8-4. The prior,
/// 0.5, gives gain 2 on the first corners.
/// </remarks>
public sealed class LoadScale
{
    public const double Prior = 0.5;
    public const double MinP95 = 0.25;   // gain 4
    public const double MaxP95 = 1.25;   // gain 0.8
    public const double AttackS = 1.0;
    public const double HalfLifeS = 300.0;
    public const double RelearnS = 60.0;
    public const double RelearnAttackS = 0.5;
    public const double RelearnHalfLifeS = 20.0;

    private double _relearnLeftS;

    public LoadScale(double p95 = Prior) => P95 = Math.Clamp(p95, MinP95, MaxP95);

    public double P95 { get; private set; }

    /// <summary>Effective gain, 1 / p95, within 0.8-4.</summary>
    public double Gain => 1.0 / P95;

    public bool Relearning => _relearnLeftS > 0;

    /// <summary>Starts again from <paramref name="p95"/> (a stored value or the prior), learning fast for a minute.</summary>
    public void Relearn(double p95)
    {
        P95 = Math.Clamp(double.IsFinite(p95) ? p95 : Prior, MinP95, MaxP95);
        _relearnLeftS = RelearnS;
    }

    /// <summary>One driving tick with the smoothed load.</summary>
    public void Update(double load, double dt)
    {
        if (dt <= 0)
            return;
        bool fast = _relearnLeftS > 0;
        _relearnLeftS = Math.Max(_relearnLeftS - dt, 0);
        if (load > P95)
            P95 += (load - P95) * (1 - Math.Exp(-dt / (fast ? RelearnAttackS : AttackS)));
        else
            P95 = load + (P95 - load) * Math.Pow(0.5, dt / (fast ? RelearnHalfLifeS : HalfLifeS));
        P95 = Math.Clamp(P95, MinP95, MaxP95);
    }

    /// <summary>ks = base + min(1, load / p95) x (1 - base).</summary>
    public double Stiffness(double load, double @base)
    {
        @base = Math.Clamp(@base, 0, 1);
        return @base + Math.Min(1.0, Math.Abs(load) / P95) * (1 - @base);
    }
}

