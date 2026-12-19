using System.Diagnostics;

namespace X360WheelBridge.Wheel;

/// <summary>
/// Real steering torque through the wheel's effect-upload protocol
/// (docs/PROTOCOL.md section 4.0): one constant-force effect at index 1 is
/// kept alive, and every change of torque is a single live parameter update.
/// </summary>
/// <remarks>
/// Safety: the effect is created with a finite duration (FF, about 2.5-4.5 s)
/// and restarted (stop + start) every <see cref="KeepaliveMs"/>, the way
/// x360wheel-ffb does. If the bridge crashes or hangs, the wheel stops pushing
/// by itself within a few seconds. Clean exits run <see cref="Shutdown"/>,
/// which stops and frees the effect and gives the wheel its autocentre back.
///
/// Effects are created once per connection, never per update: the wheel's
/// effect memory fills after ~55-110 creates.
/// </remarks>
public sealed class EffectForceOutput
{
    private const byte Index = 1;            // index 0 is rejected
    private const byte Duration = 0xFF;      // longest finite duration
    private const int KeepaliveMs = 2000;    // restart well before FF runs out
    private const int MinUpdateIntervalMs = 8;   // <= 125 Hz of parameter updates
    private const int MinSetupIntervalMs = 1000; // don't hammer a wheel that keeps rejecting

    private readonly Action<byte[]> _send;
    private readonly FfbConfig _config;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private volatile bool _needsSetup = true;
    private bool _active;
    private sbyte _lastMagnitude;
    private double _lastUpdateMs = double.NegativeInfinity;
    private double _lastStartMs;
    private double _lastSetupMs = double.NegativeInfinity;

    // On-wheel condition effects, played by the wheel from its own position
    // and speed, so with no radio or game latency in the loop.
    public const byte WheelDamperIndex = 2;
    public const byte NativeSpringIndex = 3;
    public const byte NativeDamperIndex = 4;
    public const byte NativeInertiaIndex = 5;
    public const byte NativeFrictionIndex = 6;
    public const byte HybridSpringIndex = 7;
    public const byte WheelFrictionIndex = 8;
    /// <summary>Ffb.WheelDamperCount: copies of the damper after the first (index 2).</summary>
    public static readonly byte[] WheelDamperCopyIndexes = { 9, 10 };
    /// <summary>Ffb.ConsoleSpringCount: copies of the Console spring after the first (index 7).</summary>
    public static readonly byte[] SpringCopyIndexes = { 11, 12, 13 };   // 13: only with the autocentre off
    /// <summary>
    /// The most effect slots the bridge will use at once. The wheel's pool
    /// size is not known: x360wheel-ffb has used indexes up to 250, and effect
    /// memory filled after 55-110 creates (PROTOCOL.md 4.0.5, 4.0.10). 16 is
    /// a conservative ceiling; the device state's "pool full" bit and a
    /// create's 98 reply would show it being reached.
    /// </summary>
    public const int MaxEffectSlots = 16;

    /// <summary>Spring indexes: the Hybrid/Console spring and its copies (the scheduler gives them spring priority).</summary>
    public static bool IsSpringIndex(byte index) => index == HybridSpringIndex || Array.IndexOf(SpringCopyIndexes, index) >= 0;
    private const int MinConditionUpdateMs = 18;   // lets 50 Hz Track blocks through tick jitter

    private sealed class ConditionSlot
    {
        public ConditionSlot(byte index, byte type, bool finite = true) { Index = index; Type = type; Finite = finite; }
        public readonly byte Index;
        public readonly byte Type;
        /// <summary>Duration FF and a stop + start every 2 s; else duration 00 (until stopped), no refresh.</summary>
        public bool Finite;
        public ConditionBlock? Desired;
        public ConditionBlock? Sent;
        public bool Created;
        public bool Playing;
        public double LastStartMs;
        public double LastBlockMs = double.NegativeInfinity;
    }

    private readonly ConditionSlot _wheelDamper = new(WheelDamperIndex, WheelProtocol.EffectTypeDamper);
    private readonly ConditionSlot[] _native =
    {
        new(NativeSpringIndex, WheelProtocol.EffectTypeSpring),
        new(NativeDamperIndex, WheelProtocol.EffectTypeDamper),
        new(NativeInertiaIndex, WheelProtocol.EffectTypeInertia),
        new(NativeFrictionIndex, WheelProtocol.EffectTypeFriction),
    };
    private readonly ConditionSlot _hybridSpring = new(HybridSpringIndex, WheelProtocol.EffectTypeSpring);
    private readonly ConditionSlot _wheelFriction = new(WheelFrictionIndex, WheelProtocol.EffectTypeFriction);
    private readonly ConditionSlot[] _damperCopies;
    private readonly ConditionSlot[] _springCopies;
    private IEnumerable<ConditionSlot> Slots =>
        _native.Prepend(_wheelDamper).Append(_hybridSpring).Append(_wheelFriction).Concat(_damperCopies).Concat(_springCopies);

    /// <summary>
    /// Effect slots this config uses, for the run header: "1 constant, 2 9 damper x2, ...".
    /// </summary>
    public static string DescribeSlots(FfbConfig config)
    {
        var parts = new List<string> { "1 constant" };
        if (config.WheelDamperInUse > 0)
        {
            var idx = new[] { WheelDamperIndex }.Concat(WheelDamperCopyIndexes.Take(config.WheelDamperCount - 1));
            parts.Add($"{string.Join(" ", idx)} damper{(config.WheelDamperCount > 1 ? $" x{config.WheelDamperCount}" : "")}");
        }
        if (config.NativeConditions)
            parts.Add("3-6 game conditions");
        if (config.Mode is FfbMode.Hybrid or FfbMode.Console && SpringCount(config) > 0)
        {
            int n = SpringCount(config);
            var idx = new[] { HybridSpringIndex }.Concat(SpringCopyIndexes.Take(n - 1));
            parts.Add($"{string.Join(" ", idx)} spring{(n > 1 ? $" x{n}" : "")}");
        }
        if (config.WheelFriction > 0)
            parts.Add($"{WheelFrictionIndex} friction");
        return $"{string.Join(", ", parts)} ({SlotsUsed(config)} of at most {MaxEffectSlots})";
    }

    /// <summary>Copies of the spring: Ffb.ConsoleSpringCount in Console mode, else 1.</summary>
    public static int SpringCount(FfbConfig config) =>
        config.Mode != FfbMode.Console ? 1
        : config.ConsoleSpringSource == ConsoleSpringSource.Autocentre ? 0
        : config.ConsoleSpringCount;

    /// <summary>Slots the config can have in use at once.</summary>
    public static int SlotsUsed(FfbConfig config) =>
        1 + (config.WheelDamperInUse > 0 ? config.WheelDamperCount : 0) + (config.NativeConditions ? 4 : 0)
        + (config.Mode is FfbMode.Hybrid or FfbMode.Console ? SpringCount(config) : 0) + (config.WheelFriction > 0 ? 1 : 0);

    public EffectForceOutput(Action<byte[]> send, FfbConfig config)
    {
        _send = send;
        _config = config;
        // Ffb.InfiniteConditions: the damper, the friction and the game's own
        // conditions play until stopped (duration 00, [x360tw]), so they need
        // no 2 s refresh on the radio. They only resist motion (a game
        // spring pulls to its centre), so one left running by a crash is
        // harmless. The constant and the hybrid spring (whose centre can be
        // off to one side) stay finite with the refresh.
        if (SlotsUsed(config) > MaxEffectSlots)
            throw new InvalidOperationException($"This config needs {SlotsUsed(config)} effect slots; the bridge allows {MaxEffectSlots}.");
        _damperCopies = WheelDamperCopyIndexes.Take(Math.Max(config.WheelDamperCount, 1) - 1)
            .Select(i => new ConditionSlot(i, WheelProtocol.EffectTypeDamper)).ToArray();
        _springCopies = SpringCopyIndexes.Take(Math.Max(SpringCount(config), 1) - 1)
            .Select(i => new ConditionSlot(i, WheelProtocol.EffectTypeSpring)).ToArray();
        bool infinite = config.InfiniteConditions;
        _wheelDamper.Finite = _wheelFriction.Finite = !infinite;
        foreach (var slot in _native.Concat(_damperCopies))
            slot.Finite = !infinite;
        if (config.WheelDamperInUse > 0)
        {
            _wheelDamper.Desired = ConditionBlock.Symmetric(config.WheelDamperInUse);
            foreach (var copy in _damperCopies)
                copy.Desired = _wheelDamper.Desired;
        }
        if (config.WheelFriction > 0)
            _wheelFriction.Desired = ConditionBlock.Symmetric(config.WheelFriction);
    }

    /// <summary>
    /// Telemetry speed weight: the on-wheel damper (and its copies) at
    /// Ffb.WheelDamper x <paramref name="scale"/>. Nothing when the damper is
    /// off. The caller limits how often this changes.
    /// </summary>
    public void SetWheelDamperScale(double scale)
    {
        if (_config.WheelDamperInUse <= 0)
            return;
        _wheelDamper.Desired = ConditionBlock.Symmetric(_config.WheelDamperInUse * Math.Clamp(scale, 0, 1));
        foreach (var copy in _damperCopies)
            copy.Desired = _wheelDamper.Desired;
    }

    /// <summary>The bridge's own on-wheel damper (Ffb.WheelDamper), or null when off.</summary>
    public ConditionBlock? WheelDamperBlock => _wheelDamper.Desired;

    /// <summary>
    /// The game's condition effects to play on the wheel (Ffb.NativeConditions):
    /// spring, damper, inertia, friction, each null when none is playing. Run
    /// loop thread, before <see cref="Update"/>.
    /// </summary>
    public void SetNativeConditions(ConditionBlock? spring, ConditionBlock? damper,
        ConditionBlock? inertia, ConditionBlock? friction)
    {
        _native[0].Desired = spring;
        _native[1].Desired = damper;
        _native[2].Desired = inertia;
        _native[3].Desired = friction;
    }

    /// <summary>
    /// Ffb.Mode = Hybrid: the fitted centring spring (index 7), or null to
    /// stop it. Run loop thread, before <see cref="Update"/>. Block changes
    /// are rate-limited by the caller and again here (20 ms).
    /// </summary>
    public void SetHybridSpring(ConditionBlock? spring)
    {
        // Console's copies (Ffb.ConsoleSpringCount) follow in the same tick.
        _hybridSpring.Desired = spring;
        foreach (var copy in _springCopies)
            copy.Desired = spring;
    }

    /// <summary>The bridge's own on-wheel friction (Ffb.WheelFriction), or null when off.</summary>
    public ConditionBlock? WheelFrictionBlock => _wheelFriction.Desired;

    /// <summary>Condition effects playing on the wheel now, for the status line.</summary>
    public int ConditionsPlaying => Slots.Count(c => c.Playing);

    /// <summary>True once the effect has been created and started on this connection.</summary>
    public bool IsActive => _active;

    /// <summary>Last magnitude sent, -127..127 (+ = rim right).</summary>
    public sbyte LastMagnitude => _lastMagnitude;

    public long Setups { get; private set; }
    public long Updates { get; private set; }
    public long Rejections { get; private set; }

    /// <summary>
    /// The wheel (re)connected or reported a rejection: it has lost our effect
    /// (or never had it), so everything is sent again on the next update.
    /// Safe to call from any thread.
    /// </summary>
    public void Invalidate() => _needsSetup = true;

    /// <summary>
    /// An ACK reported a rejected block. Triggers a fresh setup, at most once
    /// every 5 s so a wheel that keeps rejecting something does not get reset
    /// over and over (each setup briefly drops the force). Any thread.
    /// </summary>
    public void OnRejected()
    {
        Rejections++;
        if (_clock.Elapsed.TotalMilliseconds - _lastSetupMs > 5000)
            _needsSetup = true;
    }

    /// <summary>
    /// Sets the force, -127..127. Call this every FFB tick even when the
    /// value has not changed: it also keeps the effect alive.
    /// </summary>
    /// <summary>The magnitude asked for on the last <see cref="Update"/> (sent or not).</summary>
    public sbyte LastRequested { get; private set; }

    public void Update(sbyte magnitude)
    {
        LastRequested = magnitude;
        double now = _clock.Elapsed.TotalMilliseconds;

        if (_needsSetup || !_active)
        {
            if (now - _lastSetupMs < MinSetupIntervalMs)
                return;
            Setup(magnitude, now);
            return;
        }

        if (now - _lastStartMs >= KeepaliveMs)
        {
            // A start while playing does not reset the duration timer; stop +
            // start does. RawBackend flips the toggle bit if a packet repeats.
            _send(WheelProtocol.Stop(Index));
            _send(WheelProtocol.Start(Index));
            _lastStartMs = now;
        }

        bool changed = magnitude != _lastMagnitude;
        bool stale = magnitude != 0 && _config.ResendIntervalMs > 0 && now - _lastUpdateMs >= _config.ResendIntervalMs;
        if ((changed || stale) && now - _lastUpdateMs >= MinUpdateIntervalMs)
        {
            _send(WheelProtocol.ConstantParams(Index, magnitude));
            _lastMagnitude = magnitude;
            _lastUpdateMs = now;
            Updates++;
        }

        foreach (var slot in Slots)
            Service(slot, now);
    }

    /// <summary>
    /// Brings one condition effect to its desired state: created, block
    /// sent (on change, at most every 20 ms), started, restarted every
    /// <see cref="KeepaliveMs"/> like the constant (finite duration FF, so a
    /// dead bridge leaves nothing running), or stopped when no longer wanted.
    /// </summary>
    private void Service(ConditionSlot slot, double now)
    {
        if (slot.Desired is not { } want)
        {
            if (slot.Playing)
            {
                _send(WheelProtocol.Stop(slot.Index));
                slot.Playing = false;
            }
            return;
        }

        if (!slot.Created)
        {
            _send(WheelProtocol.CreateCondition(slot.Index, slot.Type, slot.Finite ? Duration : (byte)0x00));
            slot.Created = true;
            slot.Sent = null;
        }
        if (slot.Sent != want && (slot.Sent is null || now - slot.LastBlockMs >= MinConditionUpdateMs))
        {
            _send(WheelProtocol.Condition(slot.Index, want));
            slot.Sent = want;
            slot.LastBlockMs = now;
        }
        if (!slot.Playing)
        {
            _send(WheelProtocol.Start(slot.Index));
            slot.Playing = true;
            slot.LastStartMs = now;
        }
        else if (slot.Finite && now - slot.LastStartMs >= KeepaliveMs)
        {
            _send(WheelProtocol.Stop(slot.Index));
            _send(WheelProtocol.Start(slot.Index));
            slot.LastStartMs = now;
        }
    }

    private void Setup(sbyte magnitude, double now)
    {
        _lastSetupMs = now;
        _needsSetup = false;
        // The reset below clears the wheel's effect memory: every condition
        // effect is created again on the next update.
        foreach (var slot in Slots)
        {
            slot.Created = slot.Playing = false;
            slot.Sent = null;
        }

        // Reset clears effect memory and re-enables the motors - and turns the
        // autocentre back on, so the autocentre choice comes after it.
        // A short gap between setup packets (once per connection): ffbtest,
        // which works on hardware, spaced them 150 ms apart; the wheel needs
        // the reset to land before the effect is created.
        SendSpaced(WheelProtocol.DeviceControl(WheelProtocol.ControlReset), 50);
        SendSpaced(WheelProtocol.DeviceControl(ClampGain(_config.WheelDeviceGain)), 10);
        SendSpaced(WheelProtocol.DeviceControl(_config.KeepWheelAutocentreInUse
            ? WheelProtocol.ControlAutocentreOn
            : WheelProtocol.ControlAutocentreOff), 10);
        SendSpaced(WheelProtocol.CreateConstant(Index, Duration), 10);
        SendSpaced(WheelProtocol.ConstantParams(Index, magnitude), 10);
        SendSpaced(WheelProtocol.ZeroEnvelope(Index), 10);
        _send(WheelProtocol.Start(Index));
        now = _clock.Elapsed.TotalMilliseconds;

        _lastMagnitude = magnitude;
        _lastUpdateMs = now;
        _lastStartMs = now;
        _active = true;
        Setups++;
    }

    private void SendSpaced(byte[] packet, int gapMs)
    {
        _send(packet);
        if (!SenderSpaces)
            Thread.Sleep(gapMs);
    }

    /// <summary>
    /// The sender queues and spaces packets itself (RawBackend's output
    /// scheduler, in run), so setup does not sleep on the caller's thread.
    /// </summary>
    public bool SenderSpaces { get; set; }

    /// <summary>Zero force immediately, keeping the effect.</summary>
    public void Zero()
    {
        if (!_active)
            return;
        _send(WheelProtocol.ConstantParams(Index, 0));
        _lastMagnitude = 0;
        _lastUpdateMs = _clock.Elapsed.TotalMilliseconds;
    }

    /// <summary>
    /// Stop and free the effect, turn the wheel's autocentre back on and the
    /// rumble off, so the wheel is left as it powers up. Every step is
    /// attempted even if one fails.
    /// </summary>
    /// <remarks>
    /// The packets are spaced <see cref="ShutdownGapMs"/> apart, like setup,
    /// rather than sent back to back: the receiver forwards them over the
    /// radio, and a burst of six packets in a millisecond, with the handle
    /// closed straight after, was the shutdown in use when restarts started
    /// leaving the wheel connected but silent (PROTOCOL.md 2.1.2). Whether
    /// the burst was the cause is not known. Stop-all (0B 03) is no longer
    /// sent: stop and free of our one effect say the same thing, and the
    /// fewer packets the better until the trigger is understood.
    /// </remarks>
    public void Shutdown()
    {
        if (!_active && Setups == 0)
            return;
        Step(WheelProtocol.ConstantParams(Index, 0));
        Step(WheelProtocol.Stop(Index));
        foreach (var slot in Slots.Where(c => c.Created))
        {
            if (slot.Playing)
                Step(WheelProtocol.Stop(slot.Index));
            Step(WheelProtocol.Free(slot.Index));
            slot.Created = slot.Playing = false;
            slot.Sent = null;
        }
        Step(WheelProtocol.Free(Index));
        // Console Autocentre changes the device gain: leave it as configured.
        Step(WheelProtocol.DeviceControl(ClampGain(_config.WheelDeviceGain)));
        Step(WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOn));
        Step(WheelProtocol.RumbleOff());
        _active = false;
        _needsSetup = true;
        _lastMagnitude = 0;

        void Step(byte[] packet)
        {
            try { _send(packet); } catch { /* the wheel may already be gone */ }
            Thread.Sleep(ShutdownGapMs);
        }
    }

    /// <summary>Gap between shutdown packets; the last one also gives the receiver time to send it.</summary>
    public const int ShutdownGapMs = 20;

    /// <summary>Device gain is 0x40 (none) to 0x7F (full).</summary>
    public static byte ClampGain(int gain) => (byte)Math.Clamp(gain, 0x40, 0x7F);

    /// <summary>Signed torque -1..1 (+ = right) to the wheel's int8 magnitude.</summary>
    public static sbyte ToMagnitude(double torque) =>
        (sbyte)Math.Round(Math.Clamp(torque, -1.0, 1.0) * 127.0);
}
