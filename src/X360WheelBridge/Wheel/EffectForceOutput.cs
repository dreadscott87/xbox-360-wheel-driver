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

    public EffectForceOutput(Action<byte[]> send, FfbConfig config)
    {
        _send = send;
        _config = config;
    }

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
    public void Update(sbyte magnitude)
    {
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
    }

    private void Setup(sbyte magnitude, double now)
    {
        _lastSetupMs = now;
        _needsSetup = false;

        // Reset clears effect memory and re-enables the motors - and turns the
        // autocentre back on, so the autocentre choice comes after it.
        // A short gap between setup packets (once per connection): ffbtest,
        // which works on hardware, spaced them 150 ms apart; the wheel needs
        // the reset to land before the effect is created.
        SendSpaced(WheelProtocol.DeviceControl(WheelProtocol.ControlReset), 50);
        SendSpaced(WheelProtocol.DeviceControl(ClampGain(_config.WheelDeviceGain)), 10);
        SendSpaced(WheelProtocol.DeviceControl(_config.KeepWheelAutocentre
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
        Thread.Sleep(gapMs);
    }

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
        Step(WheelProtocol.Free(Index));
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
