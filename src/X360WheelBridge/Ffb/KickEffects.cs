using X360WheelBridge.VirtualPad;

namespace X360WheelBridge.Ffb;

/// <summary>
/// One-shot jolts the bridge adds on its own: gear shifts (Ffb.ShiftKick)
/// and Ffb.Impact (a sudden step in the game's force, such as a kerb).
/// Pure; the run loop calls it every tick and adds what it returns, after
/// the engine, so no slew, rise or lead limit touches the pulse.
/// </summary>
/// <remarks>
/// Upshift kick: a sharp jolt, a force pulse of UpshiftKickForce for
/// UpshiftKickMs, plus the small (high) motor at UpshiftKickRumble for
/// UpshiftKickRumbleMs. Downshift clunk: heavier and lower, the big (deep)
/// motor at DownshiftClunkRumble for DownshiftClunkRumbleMs, plus a double
/// tap: DownshiftClunkForce for DownshiftClunkMs, a DownshiftClunkGapMs gap,
/// then DownshiftClunkSecondForce for DownshiftClunkMs. The pulse pushes
/// against the rim's side (-sign(steering)), so it reads as a jolt in the
/// hands; within +-0.01 of the centre it alternates from shift to shift.
/// The shift comes from telemetry (the real gear, automatics too) or, with
/// no telemetry, from the paddles: RB up, LB down (another
/// Ffb.ShiftKickButtons button counts as up).
///
/// Impact: |tau(now) - tau(30 ms ago)| above Ffb.ImpactThreshold fires both
/// motors at ImpactRumble for ImpactMs, at most once per
/// <see cref="ImpactCooldownMs"/>. This is not RumbleImpactMaxMs, which
/// picks out a game's own short effects by their duration; EVO sends no such
/// effects, only one constant force, so steps in that force are all there is.
/// </remarks>
public sealed class KickEffects
{
    public const ushort UpButton = 0x0200;     // RB, the right paddle
    public const ushort DownButton = 0x0100;   // LB, the left paddle
    public const double CentreBand = 0.01;
    public const double ImpactWindowMs = 30.0;
    public const double ImpactCooldownMs = 150.0;

    private readonly FfbConfig _config;
    private readonly ushort _gearMask;
    private ushort _lastButtons;
    private double _shiftStartMs = double.NegativeInfinity;
    private bool _shiftUp;
    private double _pulseSign = 1;
    private double _impactUntil = double.NegativeInfinity;
    private double _lastImpactMs = double.NegativeInfinity;
    private readonly Queue<(double Ms, double Tau)> _history = new();

    public KickEffects(FfbConfig config, ushort gearMask)
    {
        _config = config;
        _gearMask = gearMask;
    }

    /// <summary>Ffb.ShiftKickButtons as a button mask (Pad.Buttons names); not set = the paddles, LB and RB.</summary>
    public static ushort GearMask(FfbConfig config) =>
        PadMapper.ButtonMask(config.ShiftKickButtons ?? new List<string> { "LB", "RB" }, PadMode.MenuOnly, out _);

    public long Shifts { get; private set; }
    public long Impacts { get; private set; }

    /// <summary>
    /// The (debounced) wheel buttons this tick. A new press of a gear button
    /// starts a kick: true = up, false = down, null = none.
    /// </summary>
    public bool? OnButtons(ushort buttons, double nowMs, double steering)
    {
        ushort pressed = (ushort)(buttons & ~_lastButtons & _gearMask);
        _lastButtons = buttons;
        if (pressed == 0 || SuppressPaddles || !_config.ShiftKick)
            return null;
        bool up = (pressed & DownButton) == 0 || (pressed & UpButton) != 0;
        Shift(up, nowMs, steering);
        return up;
    }

    /// <summary>
    /// True while telemetry reports the gear: the kick then comes from
    /// <see cref="Shift"/> on a real gear change, and a paddle press alone
    /// does nothing, so one shift cannot kick twice.
    /// </summary>
    public bool SuppressPaddles { get; set; }

    /// <summary>A gear change (from a paddle, or from telemetry): starts the upshift kick or the downshift clunk.</summary>
    public void Shift(bool up, double nowMs, double steering)
    {
        if (!_config.ShiftKick)
            return;
        Shifts++;
        _shiftUp = up;
        _shiftStartMs = nowMs;
        _pulseSign = Math.Abs(steering) >= CentreBand ? -Math.Sign(steering) : -_pulseSign;
    }

    /// <summary>True from a kick's start until its rumble and pulse are over.</summary>
    public bool KickActive(double nowMs)
    {
        double t = nowMs - _shiftStartMs;
        double length = _shiftUp
            ? Math.Max(_config.UpshiftKickRumbleMs, _config.UpshiftKickMs)
            : Math.Max(_config.DownshiftClunkRumbleMs, 2 * _config.DownshiftClunkMs + _config.DownshiftClunkGapMs);
        return t >= 0 && t < length;
    }

    /// <summary>The game's force this FFB tick (wheel frame). A big step starts an impact burst.</summary>
    public void OnGameForce(double tau, double nowMs)
    {
        _history.Enqueue((nowMs, tau));
        // Keep the oldest sample that is still at least the window old.
        while (_history.Count > 1 && nowMs - _history.ElementAt(1).Ms >= ImpactWindowMs)
            _history.Dequeue();
        if (!_config.Impact || _history.Count < 2)
            return;
        var (oldMs, oldTau) = _history.Peek();
        if (nowMs - oldMs > ImpactWindowMs * 2)
            return;   // a gap in the ticks: no fair comparison
        if (Math.Abs(tau - oldTau) > _config.ImpactThreshold && nowMs - _lastImpactMs >= ImpactCooldownMs)
        {
            Impacts++;
            _lastImpactMs = nowMs;
            _impactUntil = nowMs + _config.ImpactMs;
        }
    }

    /// <summary>Rumble now, 0-255 per motor (0 = none): the shift's own motor, the impact on both, the louder wins.</summary>
    public (byte Small, byte Big) Rumble(double nowMs)
    {
        int small = 0, big = 0;
        double t = nowMs - _shiftStartMs;
        if (t >= 0)
        {
            if (_shiftUp && t < _config.UpshiftKickRumbleMs) small = _config.UpshiftKickRumble;
            if (!_shiftUp && t < _config.DownshiftClunkRumbleMs) big = _config.DownshiftClunkRumble;
        }
        if (nowMs < _impactUntil)
        {
            small = Math.Max(small, _config.ImpactRumble);
            big = Math.Max(big, _config.ImpactRumble);
        }
        return ((byte)Math.Clamp(small, 0, 255), (byte)Math.Clamp(big, 0, 255));
    }

    /// <summary>Constant-force pulse to add now (0 outside a pulse): one tap up, a double tap down.</summary>
    public double Force(double nowMs)
    {
        double t = nowMs - _shiftStartMs;
        if (t < 0)
            return 0;
        if (_shiftUp)
            return t < _config.UpshiftKickMs ? _pulseSign * _config.UpshiftKickForce : 0;
        int tap = _config.DownshiftClunkMs, gap = _config.DownshiftClunkGapMs;
        if (t < tap) return _pulseSign * _config.DownshiftClunkForce;
        if (t >= tap + gap && t < 2 * tap + gap) return _pulseSign * _config.DownshiftClunkSecondForce;
        return 0;
    }

    public void Reset()
    {
        _lastButtons = 0;
        _shiftStartMs = _impactUntil = double.NegativeInfinity;
        _history.Clear();
    }
}
