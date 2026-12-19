namespace X360WheelBridge.Ffb;

/// <summary>
/// Pulls rumble texture out of the game's force signal: road noise, kerbs and
/// bumps that a game such as Assetto Corsa EVO carries as fast changes in one
/// constant force rather than as periodic effects.
/// </summary>
/// <remarks>
/// Fed once per FFB tick (Ffb.UpdateHz, 100 Hz by default) with the summed
/// open-loop game force:
/// <list type="number">
/// <item>Two cascaded one-pole high-pass filters at <see cref="CutoffHz"/>
/// remove the steering load. Second order, so a 1-2 Hz cornering swing of
/// full amplitude stays well under the dead zone.</item>
/// <item>The absolute value is followed by a fast envelope (attack
/// <see cref="AttackMs"/>, release <see cref="ReleaseMs"/>) and a slow one
/// (<see cref="SustainMs"/>).</item>
/// <item>Sustained buzz goes to the small motor, and transients (the fast
/// envelope above what the slow one accounts for) to the big one. The slow
/// envelope is scaled by pi/2, the peak-to-mean ratio of a sine, so a steady
/// buzz puts little on the big motor.</item>
/// <item>A dead zone of Ffb.RumbleTextureThreshold (in torque units, after the
/// filter) keeps a steady or slowly varying drive silent.
/// <see cref="FullScale"/> is the filtered level that gives full
/// rumble.</item>
/// </list>
/// Bandwidth: the game updates its constant force at about 30-60 Hz and the
/// bridge samples it every tick (100 Hz), so the signal holds nothing above
/// half the game's update rate, about 15-30 Hz. The 10 Hz cutoff leaves
/// roughly the 10-30 Hz band, which is where kerbs and road texture are.
/// Higher-frequency buzz cannot be recovered; the small motor's own pitch
/// supplies that feel.
/// </remarks>
public sealed class TextureExtractor
{
    public const double CutoffHz = 10.0;
    public const double AttackMs = 5.0;
    public const double ReleaseMs = 60.0;
    public const double SustainMs = 250.0;
    public const double FullScale = 0.12;
    private const double SineCrest = Math.PI / 2;
    private const double MaxGapMs = 100.0;

    private double _threshold;
    private double _lastMs = double.NaN;
    private double _x, _h1, _h2;
    private double _fast, _slow;

    public TextureExtractor(double threshold) => _threshold = threshold;

    /// <summary>Dead zone, in torque units after the filter.</summary>
    public double Threshold
    {
        get => _threshold;
        set => _threshold = Math.Max(0, value);
    }

    /// <summary>Last output, 0..1 per motor.</summary>
    public (double Small, double Big) Level { get; private set; }

    /// <summary>
    /// Feeds one sample of the game force at <paramref name="nowMs"/> and
    /// returns the texture level for each motor, 0..1. The first sample, or
    /// one after a gap of over 100 ms, only primes the filter, so starting
    /// up or resuming does not produce a false bump.
    /// </summary>
    public (double Small, double Big) Update(double force, double nowMs)
    {
        double dt = nowMs - _lastMs;
        if (double.IsNaN(dt) || dt <= 0 || dt > MaxGapMs)
        {
            Reset();
            _lastMs = nowMs;
            _x = force;
            return Level;
        }
        _lastMs = nowMs;

        double rc = 1000.0 / (2 * Math.PI * CutoffHz);   // ms
        double a = rc / (rc + dt);
        double h1 = a * (_h1 + force - _x);
        double h2 = a * (_h2 + h1 - _h1);
        _x = force;
        _h1 = h1;
        _h2 = h2;

        double r = Math.Abs(h2);
        double fastTau = r > _fast ? AttackMs : ReleaseMs;
        _fast += (r - _fast) * (1 - Math.Exp(-dt / fastTau));
        _slow += (r - _slow) * (1 - Math.Exp(-dt / SustainMs));

        double sustained = _slow * SineCrest;
        Level = (DeadZone(Math.Min(_fast, sustained)), DeadZone(_fast - sustained));
        return Level;
    }

    private double DeadZone(double v) =>
        Math.Clamp((v - _threshold) / Math.Max(1e-6, FullScale - _threshold), 0.0, 1.0);

    public void Reset()
    {
        _lastMs = double.NaN;
        _x = _h1 = _h2 = 0;
        _fast = _slow = 0;
        Level = (0, 0);
    }
}
