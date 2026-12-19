using X360WheelBridge.VirtualPad;

namespace X360WheelBridge.Ffb;

/// <summary>
/// One-shot jolts the bridge adds on its own: Ffb.ShiftKick (a gear paddle
/// press) and Ffb.Impact (a sudden step in the game's force, such as a kerb).
/// Pure; the run loop calls it every tick and adds what it returns.
/// </summary>
/// <remarks>
/// ShiftKick: on a press of a gear button (Ffb.ShiftKickButtons, default
/// LB/RB = the paddles) both rumble motors run at ShiftKickRumble for
/// ShiftKickMs, and, with ShiftKickForce above 0, a constant-force pulse of
/// that size plays for <see cref="PulseMs"/>: toward the centre
/// (ShiftKickTowardCentre) or alternating in sign from one shift to the next.
///
/// Impact: |tau(now) - tau(30 ms ago)| above Ffb.ImpactThreshold fires both
/// motors at ImpactRumble for ImpactMs, at most once per
/// <see cref="ImpactCooldownMs"/>. This is not RumbleImpactMaxMs, which
/// picks out a game's own short effects by their duration; EVO sends no such
/// effects, only one constant force, so steps in that force are all there is.
/// </remarks>
public sealed class KickEffects
{
    public const double PulseMs = 30.0;
    public const double ImpactWindowMs = 30.0;
    public const double ImpactCooldownMs = 150.0;

    private readonly FfbConfig _config;
    private readonly ushort _gearMask;
    private ushort _lastButtons;
    private double _shiftRumbleUntil = double.NegativeInfinity;
    private double _pulseUntil = double.NegativeInfinity;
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

    /// <summary>The (debounced) wheel buttons this tick. A new press of a gear button starts a kick.</summary>
    public void OnButtons(ushort buttons, double nowMs, double steering)
    {
        ushort pressed = (ushort)(buttons & ~_lastButtons & _gearMask);
        _lastButtons = buttons;
        if (pressed == 0 || SuppressPaddles)
            return;
        Shift(nowMs, steering);
    }

    /// <summary>
    /// True while telemetry reports the gear: the kick then comes from
    /// <see cref="Shift"/> on a real gear change, and a paddle press alone
    /// does nothing, so one shift cannot kick twice.
    /// </summary>
    public bool SuppressPaddles { get; set; }

    /// <summary>A gear change (from a paddle, or from telemetry): starts the kick.</summary>
    public void Shift(double nowMs, double steering)
    {
        if (!_config.ShiftKick)
            return;
        Shifts++;
        _shiftRumbleUntil = nowMs + _config.ShiftKickMs;
        if (_config.ShiftKickForce > 0)
        {
            _pulseSign = _config.ShiftKickTowardCentre
                ? (steering > 0.02 ? -1 : steering < -0.02 ? 1 : -_pulseSign)
                : -_pulseSign;
            _pulseUntil = nowMs + PulseMs;
        }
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

    /// <summary>Rumble level now, 0-255 on both motors (0 = none).</summary>
    public byte Rumble(double nowMs)
    {
        int level = 0;
        if (nowMs < _shiftRumbleUntil) level = Math.Max(level, _config.ShiftKickRumble);
        if (nowMs < _impactUntil) level = Math.Max(level, _config.ImpactRumble);
        return (byte)Math.Clamp(level, 0, 255);
    }

    /// <summary>Constant-force pulse to add now (0 outside a pulse).</summary>
    public double Force(double nowMs) =>
        nowMs < _pulseUntil ? _pulseSign * _config.ShiftKickForce : 0.0;

    public void Reset()
    {
        _lastButtons = 0;
        _shiftRumbleUntil = _pulseUntil = _impactUntil = double.NegativeInfinity;
        _history.Clear();
    }
}
