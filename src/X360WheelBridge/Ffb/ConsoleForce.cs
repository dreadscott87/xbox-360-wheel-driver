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

    private readonly FfbConfig _config;
    private bool _started;
    private double _load, _ks, _centre, _lowTau, _output;
    private double _lastEffectMs = double.NegativeInfinity, _lastAutocentreMs = double.NegativeInfinity;

    public ConsoleForce(FfbConfig config) => _config = config;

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
            _ks = Stiffness(_load, _config);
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

        // Optional detail: the signed force, high-passed.
        _lowTau = FfbEngine.LowPass(_lowTau, tau, DirectHighPassHz, dt);
        double detail = gameActive ? (tau - _lowTau) * _config.ConsoleDirectGain : 0;
        _output = Math.Clamp(detail, -1, 1);
        return _output;
    }

    private void PublishSpring(double nowMs)
    {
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

    /// <summary>For the status line: "cons ks 0.62 src effect | ".</summary>
    public static string StatusText(double ks, ConsoleSpringSource source) =>
        $"cons ks {ks:0.00} src {source.ToString().ToLowerInvariant()} | ";

    /// <summary>One-pole smoothing with time constant <paramref name="ms"/> (0 = none).</summary>
    private static double Smooth(double previous, double input, double ms, double dt)
    {
        if (ms <= 0)
            return input;
        double alpha = 1.0 - Math.Exp(-dt * 1000.0 / ms);
        return previous + (input - previous) * alpha;
    }
}
