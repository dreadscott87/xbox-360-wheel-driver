using X360WheelBridge.Native;
using X360WheelBridge.Wheel;

namespace X360WheelBridge.Ffb;

/// <summary>Physical state of the wheel, used by condition effects.</summary>
public struct WheelMotion
{
    /// <summary>Steering position, -1 (full left) to +1 (full right).</summary>
    public double Position;

    /// <summary>Steering velocity in position units per second.</summary>
    public double Velocity;

    /// <summary>Steering acceleration in position units per second squared.</summary>
    public double Acceleration;
}

/// <summary>Which rumble motor, if any, an effect's texture also drives.</summary>
public enum RumbleMotor
{
    None,

    /// <summary>The small, high-pitched motor (byte 5 of the wheel's rumble packet).</summary>
    Small,

    /// <summary>The big, deep motor (byte 6).</summary>
    Big,
}

/// <summary>Hybrid mode's centring model: k, centre, residual constant force, spring byte sent, fade.</summary>
public readonly record struct HybridStatus(
    double K, double Theta0, double Residual, sbyte SpringCoefficient, double Fade, bool FitAccepted, string? Rejection,
    double KEff, double Offset,
    bool Track = false, double Ks = 0, double Centre = 0, double Tau = 0, bool SafetyOff = false);

public readonly record struct FfbStatus(
    int ActiveEffects,
    int AllocatedEffects,
    double DeviceGain,
    bool ActuatorsEnabled,
    bool Paused,
    double Torque);

/// <summary>
/// Turns the PID effect stream that a game writes to the vJoy device into a
/// single signed torque value for the wheel.
/// </summary>
/// <remarks>
/// Packets arrive on a vJoy callback thread while <see cref="ComputeTorque"/>
/// runs on the feeder loop, so every access to the effect table is under
/// <see cref="_gate"/>.
/// </remarks>
public sealed class FfbEngine
{
    // vJoy allocates effect block indices 1..100.
    private const int MaxEffects = 101;

    // Reference rates used to normalise the metric that drives condition
    // effects. A wheel swept lock to lock in a quarter second moves at about
    // 8.0 position units per second, so these keep damping and inertia in a
    // sane range without needing per-game tuning.
    private const double DamperVelocityRef = 6.0;
    private const double InertiaAccelRef = 60.0;
    private const double FrictionVelocityRef = 0.5;

    private readonly object _gate = new();
    private readonly FfbEffectState[] _effects = new FfbEffectState[MaxEffects];
    private readonly FfbConfig _config;
    private readonly Action<string>? _log;

    private double _deviceGain = 1.0;
    private bool _actuatorsEnabled = true;
    private bool _paused;
    private double _lastTorque;
    private int _lastActiveCount;
    private double _lastRumbleSmall;
    private double _lastRumbleBig;
    private readonly TextureExtractor _texture;

    // Bridge-side stabilisation (Ffb.BridgeDamping, Ffb.MaxSlewPerSecond).
    private double _dampVelocity;
    private double _lastComputeMs = double.NaN;

    /// <summary>Low-pass corner on the velocity the bridge damper uses.</summary>
    internal const double BridgeDampingFilterHz = 12.0;

    // Open-loop parameter reports (constant, ramp, periodic) per second: how
    // often the game actually refreshes the forces texture is taken from.
    private long _paramReports;
    private long _paramReportsAtWindow;
    private double _paramWindowStartMs = double.NaN;
    private double _paramRate;

    public FfbEngine(FfbConfig config, Action<string>? log = null)
    {
        _config = config;
        _log = log;
        _texture = new TextureExtractor(config.RumbleTextureThreshold);
        _hybrid = new HybridForce(config);
        _console = new ConsoleForce(config);
        for (int i = 0; i < MaxEffects; i++)
            _effects[i] = new FfbEffectState();
    }

    /// <summary>Total number of PID packets seen, for diagnostics.</summary>
    public long PacketCount { get; private set; }

    public FfbStatus Status
    {
        get
        {
            lock (_gate)
            {
                int allocated = 0;
                for (int i = 1; i < MaxEffects; i++)
                    if (_effects[i].Allocated) allocated++;
                return new FfbStatus(_lastActiveCount, allocated, _deviceGain,
                    _actuatorsEnabled, _paused, _lastTorque);
            }
        }
    }

    // -----------------------------------------------------------------------
    // Packet ingestion
    // -----------------------------------------------------------------------

    /// <summary>
    /// Handles one raw FFB packet from vJoy. Called on vJoy's callback thread.
    /// </summary>
    public void HandlePacket(IntPtr packet, double nowMs)
    {
        if (VJoy.Ffb_h_Type(packet, out var type) != VJoy.FfbOk)
            return;

        lock (_gate)
        {
            PacketCount++;
            switch (type)
            {
                case FfbPacketType.SetEffect: SetEffect(packet); break;
                case FfbPacketType.SetConstantForce:
                    SetConstantForce(packet);
                    if (double.IsNaN(_constantPendingMs)) _constantPendingMs = nowMs;   // run --latency
                    break;
                case FfbPacketType.SetRampForce: SetRampForce(packet); break;
                case FfbPacketType.SetPeriodic: SetPeriodic(packet); break;
                case FfbPacketType.SetCondition: SetCondition(packet); break;
                case FfbPacketType.SetEnvelope: SetEnvelope(packet); break;
                case FfbPacketType.EffectOperation: EffectOperation(packet, nowMs); break;
                case FfbPacketType.BlockFree: BlockFree(packet); break;
                case FfbPacketType.DeviceControl: DeviceControl(packet); break;
                case FfbPacketType.DeviceGain: DeviceGain(packet); break;
                case FfbPacketType.CreateNewEffect: CreateNewEffect(packet); break;

                // Custom force data and force samples are not supported: the
                // wheel has one 8-bit output channel, so there is nothing
                // useful to do with an arbitrary waveform buffer.
                default:
                    Verbose($"ffb: ignoring packet type {type}");
                    break;
            }
        }
    }

    private FfbEffectState? Effect(int index)
    {
        if (index < 1 || index >= MaxEffects)
            return null;
        return _effects[index];
    }

    private void CreateNewEffect(IntPtr packet)
    {
        NoteNewEffect();
        if (VJoy.Ffb_h_EffNew(packet, out var type) == VJoy.FfbOk)
            Verbose($"ffb: game created a {type} effect");
    }

    /// <summary>
    /// A create with no effect loaded starts a new effect set: a new car or
    /// session, for Console auto-gain. A brief stop of play does not free
    /// effects, so it does not count.
    /// </summary>
    internal void NoteNewEffect()
    {
        lock (_gate)
        {
            bool any = false;
            for (int i = 1; i < MaxEffects; i++)
                if (_effects[i].Allocated) { any = true; break; }
            if (!any)
                EffectSetGeneration++;
        }
    }

    /// <summary>Counts new effect sets (see <see cref="NoteNewEffect"/>).</summary>
    public long EffectSetGeneration { get; private set; }

    private void SetEffect(IntPtr packet)
    {
        if (VJoy.Ffb_h_Eff_Report(packet, out var r) == VJoy.FfbOk)
            ApplyEffectReport(r);
    }

    /// <summary>
    /// A full effect report. Overwrites everything, including anything
    /// inferred by <see cref="InferType"/>.
    /// </summary>
    internal void ApplyEffectReport(in FfbEffReport r)
    {
        lock (_gate)
        {
            var e = Effect(r.EffectBlockIndex);
            if (e is null) return;

            e.Allocated = true;
            // A normal upload can send parameters before the effect report; an
            // effect that only started playing because it was inferred waits
            // for the game's real Start.
            if (e.Inferred && e.AutoPlayed) e.Playing = false;
            e.Inferred = false;
            e.AutoPlayed = false;
            e.Type = r.EffectType;
            e.DurationMs = r.Duration == 0xFFFF ? -1 : r.Duration;
            e.Gain = r.Gain / 255.0;
            e.Polar = r.Polar != 0;
            e.Direction = PolarDirection(r.Direction);
            e.DirX = CartesianSign(r.Direction);
            e.DirY = CartesianSign(r.DirY);

            Verbose($"ffb: effect {r.EffectBlockIndex} = {r.EffectType}, " +
                    $"dur={(e.DurationMs < 0 ? "inf" : e.DurationMs + "ms")}, " +
                    $"gain={r.Gain}, dir={(e.Polar ? $"polar {r.Direction}" : $"cart {e.DirX},{e.DirY}")}");
        }
    }

    /// <summary>
    /// A parameter report for an effect the engine never saw created: the
    /// bridge was restarted while the game kept running, and the game does
    /// not re-upload its effects (seen with Assetto Corsa EVO: only "start
    /// effect 2" and constant updates arrive). Adopt the type the report
    /// implies, with defaults that act on the steering axis: gain 255,
    /// infinite duration, direction east (+X; AC EVO uses polar 8191 = east).
    /// A later real effect report overwrites all of it.
    /// </summary>
    private void InferType(FfbEffectState e, int index, FfbEffectType type)
    {
        if (e.Type != FfbEffectType.None)
            return;
        e.Type = type;
        e.Allocated = true;
        e.Inferred = true;
        e.Gain = 1.0;
        e.DurationMs = -1;
        e.Polar = true;
        e.Direction = 0x40;   // east
        e.DirX = 127;
        e.DirY = 0;
        // The game is still updating it, so as far as it knows the effect is
        // playing - after a bridge restart no Start may ever come again.
        // Not for conditions: games stream constant forces, but send a
        // condition's parameters once, whether or not they ever start it
        // (AC EVO creates a damper it never starts), and spring is only a
        // guess at the type. A wrongly started spring the game never asked
        // for is worse than a missing one.
        if (!e.Playing && !e.IsCondition)
        {
            e.Playing = true;
            e.AutoPlayed = true;
            e.StartTimeMs = 0;
        }
        // In DirectInput's usual download order the parameter blocks can come
        // just before the effect report, so this can also show briefly for a
        // normal upload; the effect report then replaces it.
        Verbose($"ffb: effect {index} inferred as {type} (game did not re-upload it)");
    }

    private void SetConstantForce(IntPtr packet)
    {
        if (VJoy.Ffb_h_Eff_Constant(packet, out var c) == VJoy.FfbOk)
            ApplyConstant(c);
    }

    internal void ApplyConstant(in FfbEffConstant c)
    {
        lock (_gate)
        {
            _paramReports++;
            var e = Effect(c.EffectBlockIndex);
            if (e is null) return;
            InferType(e, c.EffectBlockIndex, FfbEffectType.Constant);
            e.Allocated = true;
            e.ConstantMagnitude = Math.Clamp(S16(c.Magnitude) / 10000.0, -1.0, 1.0);
            if (_constantLogCount++ % 50 == 0)
                Verbose($"ffb: constant {c.EffectBlockIndex} raw magnitude {c.Magnitude} -> {S16(c.Magnitude)}");
        }
    }

    private int _constantLogCount;

    /// <summary>
    /// vJoy 2.2 polar direction, 0..0x7FFF over 360 degrees, to the engine's
    /// HID 0..255 scale (0x2000 = 90 degrees = 0x40). Rounded, so the 8191
    /// that Assetto Corsa EVO sends for "east" lands on 0x40, not 0x3F; the
    /// top of the range wraps to 0 (north).
    /// </summary>
    internal static byte PolarDirection(ushort raw) => (byte)((((raw & 0x7FFF) * 256 + 0x4000) / 0x8000) & 0xFF);

    /// <summary>
    /// vJoy 2.2 cartesian component, 16-bit two's complement, reduced to its
    /// sign as -127 / 0 / +127: only the sign matters on a one-axis wheel.
    /// </summary>
    internal static sbyte CartesianSign(ushort raw) => (sbyte)(Math.Sign(unchecked((short)raw)) * 127);

    /// <summary>
    /// vJoy 2.2 hands signed effect values over as 16-bit two's complement
    /// zero-extended into a LONG: -1500 arrives as 64036. Seen on hardware with
    /// Assetto Corsa EVO. Values already in -10000..10000 pass through.
    /// </summary>
    internal static int S16(int v) => v is > short.MaxValue and <= ushort.MaxValue ? v - 0x10000 : v;

    private void SetRampForce(IntPtr packet)
    {
        if (VJoy.Ffb_h_Eff_Ramp(packet, out var r) == VJoy.FfbOk)
            ApplyRamp(r);
    }

    internal void ApplyRamp(in FfbEffRamp r)
    {
        lock (_gate)
        {
            _paramReports++;
            var e = Effect(r.EffectBlockIndex);
            if (e is null) return;
            InferType(e, r.EffectBlockIndex, FfbEffectType.Ramp);
            e.Allocated = true;
            e.RampStart = Math.Clamp(S16(r.Start) / 10000.0, -1.0, 1.0);
            e.RampEnd = Math.Clamp(S16(r.End) / 10000.0, -1.0, 1.0);
        }
    }

    private void SetPeriodic(IntPtr packet)
    {
        if (VJoy.Ffb_h_Eff_Period(packet, out var p) == VJoy.FfbOk)
            ApplyPeriodic(p);
    }

    internal void ApplyPeriodic(in FfbEffPeriod p)
    {
        lock (_gate)
        {
            _paramReports++;
            var e = Effect(p.EffectBlockIndex);
            if (e is null) return;
            // The real waveform is unknown; sine is the placeholder.
            InferType(e, p.EffectBlockIndex, FfbEffectType.Sine);
            e.Allocated = true;
            e.PeriodicMagnitude = Math.Clamp(p.Magnitude / 10000.0, 0.0, 1.0);
            e.PeriodicOffset = Math.Clamp(S16(p.Offset) / 10000.0, -1.0, 1.0);
            e.PeriodicPhaseDeg = (p.Phase % 36000) / 100.0;
            // A zero period would divide by zero below; treat it as the shortest
            // period the output rate can express.
            e.PeriodicPeriodMs = p.Period == 0 ? 10.0 : p.Period;
        }
    }

    private void SetCondition(IntPtr packet)
    {
        if (VJoy.Ffb_h_Eff_Cond(packet, out var c) == VJoy.FfbOk)
            ApplyCondition(c);
    }

    internal void ApplyCondition(in FfbEffCond c)
    {
        lock (_gate)
        {
            var e = Effect(c.EffectBlockIndex);
            if (e is null) return;
            // Spring, damper, inertia and friction share this report; which one
            // it was is unknown, so spring is the placeholder.
            InferType(e, c.EffectBlockIndex, FfbEffectType.Spring);

            // The wheel is a single-axis device. Take the X block, and accept a Y
            // block only if the game never sent an X one (some titles send only the
            // axis they consider "steering").
            bool isY = c.IsY != 0;
            if (isY && e.HasCondition)
                return;

            e.Allocated = true;
            e.HasCondition = true;
            e.CenterOffset = Math.Clamp(S16(c.CenterPointOffset) / 10000.0, -1.0, 1.0);
            e.PosCoeff = Math.Clamp(S16(c.PosCoeff) / 10000.0, -1.0, 1.0);
            e.NegCoeff = Math.Clamp(S16(c.NegCoeff) / 10000.0, -1.0, 1.0);
            e.PosSaturation = Math.Clamp(c.PosSatur / 10000.0, 0.0, 1.0);
            e.NegSaturation = Math.Clamp(c.NegSatur / 10000.0, 0.0, 1.0);
            e.DeadBand = Math.Clamp(c.DeadBand / 10000.0, 0.0, 1.0);
        }
    }

    private void SetEnvelope(IntPtr packet)
    {
        if (VJoy.Ffb_h_Eff_Envlp(packet, out var v) == VJoy.FfbOk)
            ApplyEnvelope(v);
    }

    /// <summary>
    /// An envelope applies to constant, ramp and periodic effects alike, so
    /// it implies no type. It is kept, and the type is inferred from the
    /// next parameter report.
    /// </summary>
    internal void ApplyEnvelope(in FfbEffEnvelope v)
    {
        lock (_gate)
        {
            var e = Effect(v.EffectBlockIndex);
            if (e is null) return;
            e.Allocated = true;
            e.HasEnvelope = true;
            e.AttackLevel = Math.Clamp(v.AttackLevel / 10000.0, 0.0, 1.0);
            e.FadeLevel = Math.Clamp(v.FadeLevel / 10000.0, 0.0, 1.0);
            e.AttackTimeMs = v.AttackTime;
            e.FadeTimeMs = v.FadeTime;
        }
    }

    private void EffectOperation(IntPtr packet, double nowMs)
    {
        if (VJoy.Ffb_h_EffOp(packet, out var op) == VJoy.FfbOk)
            ApplyOperation(op, nowMs);
    }

    /// <summary>
    /// Start / solo start / stop. A start for an effect of type None (one the
    /// game created before this bridge was running) still leaves it playing:
    /// it acts as soon as a parameter report lets its type be inferred.
    /// </summary>
    internal void ApplyOperation(in FfbEffOp op, double nowMs)
    {
        lock (_gate)
        {
            var e = Effect(op.EffectBlockIndex);
            if (e is null) return;

            switch (op.EffectOp)
            {
                case FfbOp.SoloStart:
                    for (int i = 1; i < MaxEffects; i++)
                        _effects[i].Playing = false;
                    goto case FfbOp.Start;

                case FfbOp.Start:
                    e.Allocated = true;
                    e.Playing = true;
                    e.AutoPlayed = false;
                    e.StartTimeMs = nowMs;
                    e.Iterations = Math.Max(1, (int)op.LoopCount);
                    Verbose($"ffb: start effect {op.EffectBlockIndex} ({e.Type})");
                    break;

                case FfbOp.Stop:
                    e.Playing = false;
                    Verbose($"ffb: stop effect {op.EffectBlockIndex}");
                    break;
            }
        }
    }

    private void BlockFree(IntPtr packet)
    {
        if (VJoy.Ffb_h_EBI(packet, out int index) != VJoy.FfbOk)
            return;
        Effect(index)?.Reset();
        Verbose($"ffb: free effect {index}");
    }

    private void DeviceControl(IntPtr packet)
    {
        if (VJoy.Ffb_h_DevCtrl(packet, out var ctrl) != VJoy.FfbOk)
            return;

        switch (ctrl)
        {
            case FfbCtrl.EnableActuators: _actuatorsEnabled = true; break;
            case FfbCtrl.DisableActuators: _actuatorsEnabled = false; break;
            case FfbCtrl.StopAll:
                for (int i = 1; i < MaxEffects; i++) _effects[i].Playing = false;
                break;
            case FfbCtrl.DeviceReset:
                for (int i = 1; i < MaxEffects; i++) _effects[i].Reset();
                _paused = false;
                _actuatorsEnabled = true;
                _deviceGain = 1.0;
                break;
            case FfbCtrl.DevicePause: _paused = true; break;
            case FfbCtrl.DeviceContinue: _paused = false; break;
        }
        Verbose($"ffb: device control {ctrl}");
    }

    private void DeviceGain(IntPtr packet)
    {
        if (VJoy.Ffb_h_DevGain(packet, out byte gain) != VJoy.FfbOk)
            return;
        _deviceGain = gain / 255.0;
        Verbose($"ffb: device gain {gain}");
    }

    /// <summary>Stops everything and forgets every effect.</summary>
    public void ResetAll()
    {
        lock (_gate)
        {
            for (int i = 1; i < MaxEffects; i++)
                _effects[i].Reset();
            _deviceGain = 1.0;
            _actuatorsEnabled = true;
            _paused = false;
            _lastTorque = 0;
            _lastGameOut = 0;
            _lastActiveCount = 0;
            _lastRumbleSmall = _lastRumbleBig = 0;
            _texture.Reset();
            _dampVelocity = 0;
            _lastComputeMs = double.NaN;
            Array.Clear(_native);
            _hybrid.Reset();
            _console.Reset();
        }
    }

    /// <summary>
    /// Open-loop parameter reports (constant, ramp, periodic) per second over
    /// the last second or so: how often the game really updates its forces,
    /// which bounds the texture that can be recovered from them.
    /// </summary>
    public double ParameterReportsPerSecond
    {
        get { lock (_gate) return _paramRate; }
    }

    /// <summary>
    /// Rumble levels from the last <see cref="ComputeTorque"/>, 0..1 each:
    /// texture and impacts, for the wheel's rumble motors. Always zero when
    /// Ffb.RumbleMode is Off. The torque does not depend on this.
    /// </summary>
    public (double Small, double Big) Rumble
    {
        get
        {
            lock (_gate)
                return (_lastRumbleSmall, _lastRumbleBig);
        }
    }

    // -----------------------------------------------------------------------
    // Torque computation
    // -----------------------------------------------------------------------

    /// <summary>
    /// Sums every playing effect into a single torque, -1 (full left) to +1
    /// (full right). Called from the feeder loop.
    /// </summary>
    public double ComputeTorque(in WheelMotion wheel, double nowMs)
    {
        double total = 0;
        int active = 0;
        double rumbleSmall = 0, rumbleBig = 0;
        double openLoop = 0;   // game force from non-condition effects, for texture
        Array.Clear(_nativeAcc);
        double closedLoop = 0; // condition effects, computed from the wheel's motion

        lock (_gate)
        {
            if (!_config.Enabled || _paused || !_actuatorsEnabled)
            {
                _lastActiveCount = 0;
                _lastTorque = 0;
                _lastGameOut = 0;
                _lastRumbleSmall = _lastRumbleBig = 0;
                _texture.Reset();
                _dampVelocity = 0;
                _lastComputeMs = double.NaN;
                Array.Clear(_native);
                _hybrid.Reset();
            _console.Reset();
                return 0;
            }

            // Seconds since the last tick, for the damper filter and the slew
            // limit. The first tick, or one after a long gap (wheel away),
            // gets one nominal tick so neither jumps.
            double dt = double.IsNaN(_lastComputeMs) || nowMs <= _lastComputeMs || nowMs - _lastComputeMs > 100
                ? 0.01
                : (nowMs - _lastComputeMs) / 1000.0;
            _lastComputeMs = nowMs;

            if (double.IsNaN(_paramWindowStartMs) || nowMs < _paramWindowStartMs)
            {
                _paramWindowStartMs = nowMs;
                _paramReportsAtWindow = _paramReports;
            }
            else if (nowMs - _paramWindowStartMs >= 1000)
            {
                _paramRate = (_paramReports - _paramReportsAtWindow) * 1000.0 / (nowMs - _paramWindowStartMs);
                _paramWindowStartMs = nowMs;
                _paramReportsAtWindow = _paramReports;
            }

            for (int i = 1; i < MaxEffects; i++)
            {
                var e = _effects[i];
                if (!e.Allocated || !e.Playing)
                    continue;

                double t = nowMs - e.StartTimeMs;
                double total_ms = e.TotalDurationMs;
                if (total_ms >= 0 && t >= total_ms)
                {
                    e.Playing = false;
                    continue;
                }

                // Native conditions: the wheel plays them itself. Collected
                // here as condition blocks instead of being turned into torque.
                if (e.IsCondition && NativeConditionsActive)
                {
                    if (e.HasCondition)
                        AddNative(e);
                    active++;
                    continue;
                }

                double force = EffectForce(e, wheel, t);

                // Texture for the rumble motors, alongside (not instead of)
                // the torque. Taken before the zero check: a periodic effect
                // passes through zero every half cycle but is still buzzing.
                var motor = RumbleRoute(e, _config);
                if (motor != RumbleMotor.None)
                {
                    double level = RumbleLevel(e, t) * e.Gain * TypeGain(e.Type);
                    if (motor == RumbleMotor.Small) rumbleSmall += level;
                    else rumbleBig += level;
                }

                // Texture from the force signal itself: open-loop effects
                // only. Conditions (spring, damper...) react to the wheel's
                // own motion, quantisation noise included, so their
                // high-frequency content would be the motor feeding back on
                // itself, not the road.
                if (!e.IsCondition)
                    openLoop += force * e.Gain * TypeGain(e.Type);

                if (force == 0)
                {
                    active++;
                    continue;
                }

                // Conditions (spring, damper, inertia, friction) are worked
                // out here from the wheel's own motion, so they are already
                // in the wheel's frame (+ = rim right = + position) and must
                // not be flipped by InvertForce: flipped, a centring spring
                // pushes to the lock and a damper feeds motion. InvertForce
                // is for a game whose open-loop force sign is the other way.
                if (e.IsCondition)
                    closedLoop += force * e.Gain * TypeGain(e.Type);
                else
                    total += force * e.Gain * TypeGain(e.Type);
                active++;
            }

            if (_config.InvertForce)
                total = -total;
            total = (total + closedLoop) * _deviceGain * _config.OverallGain;

            // A synthetic centring spring keeps the wheel from feeling dead in
            // menus and in games that never upload a spring of their own.
            if (active == 0 && _config.IdleSpringGain > 0)
                total = -wheel.Position * _config.IdleSpringGain;

            _lastGameTorque = total;

            // Hybrid: the centring part goes to a spring on the wheel, only
            // the residual stays on the constant effect.
            if (ConsoleActive)
            {
                total = _console.Update(total, wheel.Position, active > 0, dt, nowMs);
                if (_config.ConsoleRumbleFromLoad)
                {
                    // The small motor also follows how fast the load changes.
                    double rate = dt > 0 ? Math.Abs(_console.Load - _lastConsoleLoad) / dt : 0;
                    _loadRate = LowPass(_loadRate, rate, 5.0, dt);
                    rumbleSmall += ConsoleLoadRumble(_loadRate);
                }
                _lastConsoleLoad = _console.Load;
            }
            else if (HybridActive)
                total = _hybrid.Update(total, wheel.Position, active > 0, dt, nowMs);

            // The rise limit is for the game's force only: applied to the
            // bridge damper it would delay the damping and feed the wobble.
            // Console's lead has its own rate limit and goes on after it, so
            // a full lead reaches the motor's full +-1.
            double lead = ConsoleActive ? _console.Lead : 0;
            total = RiseLimit(_lastGameOut, Math.Clamp(total - lead, -1.0, 1.0), _config.ForceRiseLimitPerSecond, dt);
            _lastGameOut = total;
            total += lead;

            // The bridge's own damper, on top of the game's force. Not scaled
            // by the game's gains (it is the wheel's friction, not an
            // effect) and kept out of the rumble texture, which reads only
            // openLoop.
            _dampVelocity = LowPass(_dampVelocity, wheel.Velocity, BridgeDampingFilterHz, dt);
            total += BridgeDamperTorque(_dampVelocity, _config.BridgeDamping ?? FfbConfig.DefaultBridgeDamping);

            total = Math.Clamp(total, -1.0, 1.0);
            total = SlewLimit(_lastTorque, total, _config.MaxSlewPerSecond, dt);

            _lastActiveCount = active;
            _lastTorque = total;
            for (int k = 0; k < 4; k++)
                _native[k] = _nativeAcc[k]?.ToBlock();
            if (_config.RumbleMode == RumbleMode.Auto)
            {
                _texture.Threshold = _config.RumbleTextureThreshold;
                var (texSmall, texBig) = _texture.Update(openLoop, nowMs);
                rumbleSmall = Math.Max(rumbleSmall, texSmall);
                rumbleBig = Math.Max(rumbleBig, texBig);
            }
            double rumbleScale = _deviceGain * _config.RumbleGain;
            _lastRumbleSmall = Math.Clamp(rumbleSmall * rumbleScale, 0.0, 1.0);
            _lastRumbleBig = Math.Clamp(rumbleBig * rumbleScale, 0.0, 1.0);
        }

        return total;
    }

    /// <summary>
    /// Set by the runner when the wheel can play condition effects itself
    /// (raw effect mode with Ffb.NativeConditions). Playing spring, damper,
    /// inertia and friction effects then add no torque; they come out of
    /// <see cref="NativeConditions"/> instead.
    /// </summary>
    public bool NativeConditionsActive { get; set; }

    /// <summary>
    /// Set by the runner for Ffb.Mode = Hybrid in raw effect mode: the
    /// game's centring is fitted and comes out of <see cref="HybridSpring"/>,
    /// and ComputeTorque returns only the residual.
    /// </summary>
    public bool HybridActive { get; set; }

    /// <summary>Set by the runner for Ffb.Mode = Console in raw effect mode (<see cref="ConsoleForce"/>).</summary>
    public bool ConsoleActive { get; set; }

    private readonly ConsoleForce _console;
    private double _lastConsoleLoad, _loadRate, _lastGameOut;

    /// <summary>Console: small-motor rumble for a load changing at <paramref name="rate"/> per second: 0.1 x rate, at most 0.3.</summary>
    internal static double ConsoleLoadRumble(double rate) => Math.Clamp(0.1 * rate, 0, 0.3);

    /// <summary>Console, source Effect: the spring for the wheel, or null.</summary>
    public ConditionBlock? ConsoleSpring
    {
        get { lock (_gate) return ConsoleActive ? _console.Spring : null; }
    }

    /// <summary>Console, source Autocentre: the device gain byte wanted, or null.</summary>
    public byte? ConsoleAutocentreGain
    {
        get { lock (_gate) return ConsoleActive ? _console.AutocentreGain : null; }
    }

    /// <summary>Console: device gain changes in the last second.</summary>
    public int ConsoleGainStepsPerSecond
    {
        get { lock (_gate) return _console.GainStepsPerSecond; }
    }

    /// <summary>Console auto-gain's learned scale (read it for the status line).</summary>
    public LoadScale ConsoleScale => _console.Scale;

    /// <summary>Console auto-gain: start again from <paramref name="p95"/>, learning fast for a minute.</summary>
    public void ConsoleRelearn(double p95)
    {
        lock (_gate) _console.Scale.Relearn(p95);
    }

    /// <summary>Console: spring strength now, 0..1.</summary>
    /// <summary>Telemetry speed weight on ConsoleBase (1 = unchanged).</summary>
    public double ConsoleBaseScale
    {
        set { lock (_gate) _console.BaseScale = value; }
    }

    public double ConsoleLead
    {
        get { lock (_gate) return _console.Lead; }
    }

    public double ConsoleKs
    {
        get { lock (_gate) return _console.Ks; }
    }

    private readonly HybridForce _hybrid;

    private double _lastGameTorque;
    private double _constantPendingMs = double.NaN;

    /// <summary>
    /// The game's force from the last ComputeTorque, in the wheel's frame
    /// (after InvertForce and the gains), before Hybrid, the bridge damper
    /// and the slew limit. For the latency loop estimate.
    /// </summary>
    public double LastGameTorque
    {
        get { lock (_gate) return _lastGameTorque; }
    }

    /// <summary>
    /// When the oldest constant-force update not yet turned into an OUT
    /// packet arrived from vJoy (the caller's clock), or NaN. run --latency.
    /// </summary>
    public double ConstantPendingMs => Volatile.Read(ref _constantPendingMs);

    public void ClearConstantPending() => Volatile.Write(ref _constantPendingMs, double.NaN);

    /// <summary>Hybrid Track: spring blocks per second (50, or 25 after the wheel rejects blocks).</summary>
    public double HybridTrackUpdateHz
    {
        get { lock (_gate) return 1000.0 / _hybrid.TrackPublishIntervalMs; }
        set { lock (_gate) _hybrid.TrackPublishIntervalMs = 1000.0 / Math.Clamp(value, 1.0, 50.0); }
    }

    /// <summary>The hybrid spring for the wheel from the last ComputeTorque, or null.</summary>
    public ConditionBlock? HybridSpring
    {
        get { lock (_gate) return HybridActive ? _hybrid.Spring : null; }
    }

    /// <summary>Why the Hybrid runaway guard switched the spring off, or null.</summary>
    public string? HybridSafetyTrip
    {
        get { lock (_gate) return _hybrid.SafetyTrip; }
    }

    /// <summary>Hybrid model state, for the status line.</summary>
    public HybridStatus Hybrid
    {
        get
        {
            lock (_gate)
                return new HybridStatus(_hybrid.K, _hybrid.Theta0, _hybrid.Residual, _hybrid.SpringCoefficient,
                    _hybrid.Fade, _hybrid.Model.Accepted, _hybrid.Model.Rejection,
                    _hybrid.KEff, _hybrid.Offset,
                    _config.HybridStyle == HybridStyle.Track, _hybrid.Ks, _hybrid.Centre, _hybrid.Tau,
                    _hybrid.SafetyTrip is not null);
        }
    }

    /// <summary>
    /// The game's playing condition effects from the last ComputeTorque,
    /// summed per type like nixxou/x360wheel-ffb does: coefficients add (each
    /// scaled by its effect gain, type gain, device gain and OverallGain),
    /// saturations take the largest, centre and dead band the last. Order:
    /// spring, damper, inertia, friction; null = none playing.
    /// </summary>
    public ConditionBlock?[] NativeConditions
    {
        get { lock (_gate) return (ConditionBlock?[])_native.Clone(); }
    }

    private readonly ConditionBlock?[] _native = new ConditionBlock?[4];
    private readonly NativeAccumulator?[] _nativeAcc = new NativeAccumulator?[4];

    private sealed class NativeAccumulator
    {
        public double Center, Right, Left, RightSat, LeftSat, Deadband;
        public ConditionBlock ToBlock() => ConditionBlock.FromFractions(Center, Right, Left, RightSat, LeftSat, Deadband);
    }

    private static int NativeSlot(FfbEffectType type) => type switch
    {
        FfbEffectType.Spring => 0,
        FfbEffectType.Damper => 1,
        FfbEffectType.Inertia => 2,
        _ => 3,   // friction
    };

    private void AddNative(FfbEffectState e)
    {
        double g = e.Gain * TypeGain(e.Type) * _deviceGain * _config.OverallGain;
        var a = _nativeAcc[NativeSlot(e.Type)] ??= new NativeAccumulator();
        a.Center = e.CenterOffset;
        a.Right += e.PosCoeff * g;
        a.Left += e.NegCoeff * g;
        a.RightSat = Math.Max(a.RightSat, e.PosSaturation * Math.Min(g, 1.0));
        a.LeftSat = Math.Max(a.LeftSat, e.NegSaturation * Math.Min(g, 1.0));
        a.Deadband = e.DeadBand;
    }

    /// <summary>
    /// The bridge damper: a torque opposing the steering velocity (position
    /// units per second), -damping x velocity, capped at full scale.
    /// </summary>
    internal static double BridgeDamperTorque(double velocity, double damping)
        => damping <= 0 ? 0.0 : Math.Clamp(-damping * velocity, -1.0, 1.0);

    /// <summary>
    /// Moves from <paramref name="previous"/> toward <paramref name="target"/>
    /// by at most maxPerSecond x dt. maxPerSecond 0 or less: no limit.
    /// </summary>
    internal static double SlewLimit(double previous, double target, double maxPerSecond, double dtSeconds)
    {
        if (maxPerSecond <= 0)
            return target;
        double step = maxPerSecond * Math.Max(dtSeconds, 0.0);
        return previous + Math.Clamp(target - previous, -step, step);
    }

    /// <summary>
    /// Ffb.ForceRiseLimitPerSecond: the force's magnitude may grow by at most
    /// maxPerSecond x dt per tick; it may fall at once. Through a sign change
    /// it falls to 0 and builds up again from there. Pressure builds instead
    /// of arriving as a nudge. maxPerSecond 0 or less: no limit.
    /// </summary>
    internal static double RiseLimit(double previous, double target, double maxPerSecond, double dtSeconds)
    {
        if (maxPerSecond <= 0)
            return target;
        double step = maxPerSecond * Math.Max(dtSeconds, 0.0);
        double from = Math.Sign(target) == Math.Sign(previous) ? Math.Abs(previous) : 0.0;
        return Math.Abs(target) <= from ? target : Math.Sign(target) * Math.Min(Math.Abs(target), from + step);
    }

    /// <summary>One-pole low-pass with its corner at <paramref name="cornerHz"/>.</summary>
    internal static double LowPass(double previous, double input, double cornerHz, double dtSeconds)
    {
        double alpha = 1.0 - Math.Exp(-2.0 * Math.PI * cornerHz * Math.Max(dtSeconds, 0.0));
        return previous + (input - previous) * alpha;
    }

    private double TypeGain(FfbEffectType type) => type switch
    {
        FfbEffectType.Constant => _config.ConstantGain,
        FfbEffectType.Ramp => _config.RampGain,
        FfbEffectType.Square or FfbEffectType.Sine or FfbEffectType.Triangle
            or FfbEffectType.SawtoothUp or FfbEffectType.SawtoothDown => _config.PeriodicGain,
        FfbEffectType.Spring => _config.SpringGain,
        FfbEffectType.Damper => _config.DamperGain,
        FfbEffectType.Inertia => _config.InertiaGain,
        FfbEffectType.Friction => _config.FrictionGain,
        _ => 0.0,
    };

    internal static double EffectForce(FfbEffectState e, in WheelMotion wheel, double tMs)
    {
        if (e.IsCondition)
            return ConditionForce(e, wheel);

        double magnitude;
        switch (e.Type)
        {
            case FfbEffectType.Constant:
                magnitude = e.ConstantMagnitude;
                break;

            case FfbEffectType.Ramp:
            {
                // With no duration there is nothing to interpolate over, so the
                // ramp just holds its start value.
                double k = e.DurationMs > 0 ? Math.Clamp(tMs / e.DurationMs, 0.0, 1.0) : 0.0;
                magnitude = e.RampStart + (e.RampEnd - e.RampStart) * k;
                break;
            }

            case FfbEffectType.Square:
            case FfbEffectType.Sine:
            case FfbEffectType.Triangle:
            case FfbEffectType.SawtoothUp:
            case FfbEffectType.SawtoothDown:
                magnitude = PeriodicValue(e, tMs);
                break;

            default:
                return 0;
        }

        return magnitude * e.Envelope(tMs) * e.DirectionX();
    }

    /// <summary>
    /// Whether an effect is texture for the rumble motors: a periodic effect
    /// at or above Ffb.RumbleMinFrequencyHz (small motor from
    /// RumbleHighFrequencyHz up, big motor below), or a constant or ramp
    /// effect short enough to be an impact (big motor).
    /// </summary>
    internal static RumbleMotor RumbleRoute(FfbEffectState e, FfbConfig config)
    {
        if (config.RumbleMode == RumbleMode.Off)
            return RumbleMotor.None;

        switch (e.Type)
        {
            case FfbEffectType.Square:
            case FfbEffectType.Sine:
            case FfbEffectType.Triangle:
            case FfbEffectType.SawtoothUp:
            case FfbEffectType.SawtoothDown:
            {
                if (e.PeriodicPeriodMs <= 0)
                    return RumbleMotor.None;
                double hz = 1000.0 / e.PeriodicPeriodMs;
                if (hz < config.RumbleMinFrequencyHz)
                    return RumbleMotor.None;
                return hz >= config.RumbleHighFrequencyHz ? RumbleMotor.Small : RumbleMotor.Big;
            }

            case FfbEffectType.Constant:
            case FfbEffectType.Ramp:
                return config.RumbleImpactMaxMs > 0 && e.DurationMs > 0 && e.DurationMs <= config.RumbleImpactMaxMs
                    ? RumbleMotor.Big
                    : RumbleMotor.None;

            default:
                return RumbleMotor.None;
        }
    }

    /// <summary>
    /// How hard an effect rumbles, 0..1, before gains: a periodic effect's
    /// amplitude (not its instantaneous value) and a constant or ramp's
    /// magnitude, both under the envelope.
    /// </summary>
    internal static double RumbleLevel(FfbEffectState e, double tMs)
    {
        double level = e.Type switch
        {
            FfbEffectType.Constant => Math.Abs(e.ConstantMagnitude),
            FfbEffectType.Ramp => Math.Abs(e.RampStart + (e.RampEnd - e.RampStart) *
                                           (e.DurationMs > 0 ? Math.Clamp(tMs / e.DurationMs, 0.0, 1.0) : 0.0)),
            FfbEffectType.Square or FfbEffectType.Sine or FfbEffectType.Triangle
                or FfbEffectType.SawtoothUp or FfbEffectType.SawtoothDown => e.PeriodicMagnitude,
            _ => 0.0,
        };
        return Math.Clamp(level * e.Envelope(tMs), 0.0, 1.0);
    }

    /// <summary>
    /// A rumble level 0..1 as a motor byte. Any non-zero level is lifted to
    /// at least <paramref name="floorPercent"/>, because weak rumble is not
    /// felt at all on this wheel (25% alone is not, 50% is).
    /// </summary>
    public static byte RumbleByte(double level, double floorPercent)
    {
        if (level < 0.01)
            return 0;
        double floor = Math.Clamp(floorPercent / 100.0, 0.0, 1.0);
        double scaled = floor + (1.0 - floor) * Math.Clamp(level, 0.0, 1.0);
        return (byte)Math.Round(scaled * 255.0);
    }

    internal static double PeriodicValue(FfbEffectState e, double tMs)
    {
        double phase = (e.PeriodicPhaseDeg / 360.0) + (tMs / e.PeriodicPeriodMs);
        phase -= Math.Floor(phase);   // wrap to 0..1

        // Waveform starting phase is not pinned down by the DirectInput docs
        // and implementations disagree: OpenFFBoard starts its square wave
        // negative and treats sawtooth up as a falling ramp. The shapes here
        // are the intuitive reading. An inverted square or sawtooth is still
        // the same waveform 180 degrees out, so this only matters if a game
        // pairs one with another effect and depends on the phase relationship.
        double wave = e.Type switch
        {
            FfbEffectType.Sine => Math.Sin(2.0 * Math.PI * phase),
            FfbEffectType.Square => phase < 0.5 ? 1.0 : -1.0,
            FfbEffectType.Triangle => 1.0 - 4.0 * Math.Abs(phase - 0.5),
            FfbEffectType.SawtoothUp => 2.0 * phase - 1.0,
            FfbEffectType.SawtoothDown => 1.0 - 2.0 * phase,
            _ => 0.0,
        };

        return Math.Clamp(e.PeriodicOffset + e.PeriodicMagnitude * wave, -1.0, 1.0);
    }

    internal static double ConditionForce(FfbEffectState e, in WheelMotion wheel)
    {
        if (!e.HasCondition)
            return 0;

        double metric = e.Type switch
        {
            FfbEffectType.Spring => wheel.Position,
            FfbEffectType.Damper => Math.Clamp(wheel.Velocity / DamperVelocityRef, -1.0, 1.0),
            FfbEffectType.Inertia => Math.Clamp(wheel.Acceleration / InertiaAccelRef, -1.0, 1.0),
            FfbEffectType.Friction => Math.Clamp(wheel.Velocity / FrictionVelocityRef, -1.0, 1.0),
            _ => 0.0,
        };

        double x = metric - e.CenterOffset;
        if (Math.Abs(x) <= e.DeadBand)
            return 0;
        x -= Math.Sign(x) * e.DeadBand;

        double coeff = x > 0 ? e.PosCoeff : e.NegCoeff;
        double force = coeff * x;

        // The two saturations bound the force independently of which side of
        // the centre the metric is on. Picking one by side and clamping
        // symmetrically gets the wrong bound whenever a game uses a negative
        // coefficient, which is legal and inverts the effect.
        force = Math.Clamp(force, -e.NegSaturation, e.PosSaturation);

        // A positive coefficient means a restoring force, so it opposes the
        // displacement that produced it.
        return -force;
    }

    private void Verbose(string message) => _log?.Invoke(message);
}
