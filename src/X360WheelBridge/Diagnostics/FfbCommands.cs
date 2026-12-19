using System.Collections.Concurrent;
using System.Diagnostics;
using X360WheelBridge.Ffb;
using X360WheelBridge.Wheel;

namespace X360WheelBridge.Diagnostics;

/// <summary>
/// Hardware-verification commands for the wheel's effect-upload force feedback
/// protocol (docs/PROTOCOL.md section 4): `send` for single packets and
/// `ffbtest` for a gentle scripted constant force. Raw (WinUSB) backend only.
/// </summary>
public static class FfbCommands
{
    /// <summary>WheelBridge send &lt;hex&gt; [&lt;hex&gt; ...] [--gap ms] [--unsafe]</summary>
    public static int Send(RawBackend raw, IReadOnlyList<string> hexPackets, int gapMs, bool allowUnsafe,
        CancellationToken token)
    {
        if (hexPackets.Count == 0)
        {
            Console.Error.WriteLine("Usage: WheelBridge send <hex> [<hex> ...] [--gap ms] [--unsafe]");
            Console.Error.WriteLine("  e.g. WheelBridge send 00000B7F 00000B10   (gain full, autocentre off)");
            return 1;
        }

        var packets = new List<byte[]>();
        foreach (string text in hexPackets)
        {
            try { packets.Add(WheelProtocol.ParseHex(text)); }
            catch (FormatException ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }

        // Check everything before sending anything.
        bool refused = false;
        foreach (var p in packets)
        {
            string? danger = WheelProtocol.WhyDangerous(p);
            if (danger is null)
                continue;
            if (allowUnsafe)
            {
                Console.WriteLine($"WARNING (--unsafe): {WheelProtocol.Hex(p)}: {danger}");
            }
            else
            {
                Console.Error.WriteLine($"Refusing {WheelProtocol.Hex(p)}: {danger}.");
                refused = true;
            }
        }
        if (refused)
        {
            Console.Error.WriteLine("Nothing was sent. Pass --unsafe to send it anyway.");
            return 1;
        }

        using var log = new InPacketLog(raw);
        foreach (var p in packets)
        {
            if (token.IsCancellationRequested)
                break;
            if (allowUnsafe)
                raw.SendRawPacketUnchecked(p);
            else
                raw.SendRawPacket(p);
            PrintSent(raw, p);
            log.PrintFor(gapMs, token);
        }
        return 0;
    }

    /// <summary>WheelBridge ffbtest [--force N] [--ms M]</summary>
    public static int FfbTest(RawBackend raw, int force, int phaseMs, CancellationToken token)
    {
        force = Math.Clamp(force, 1, 127);
        // One effect lasts at most ~2.5 s (duration FF) and is restarted every
        // phase, so if this program dies the wheel stops by itself.
        phaseMs = Math.Clamp(phaseMs, 200, 2000);
        const byte index = 1;   // index 0 is rejected

        Console.WriteLine();
        Console.WriteLine("Constant-force test");
        Console.WriteLine("===================");
        Console.WriteLine($"Pushes the rim right (+{force}), then left (-{force}), then releases (0), " +
                          $"{phaseMs} ms each. Full scale is 127.");
        Console.WriteLine("The AC adapter must be in. Clear the space around the wheel; keep a light");
        Console.WriteLine("hand near the rim. The autocentre is switched off during the test and back on");
        Console.WriteLine("afterwards (also on Ctrl+C or an error).");
        Console.Write("Press Enter to start, Ctrl+C to back out: ");
        Console.ReadLine();
        if (token.IsCancellationRequested)
            return 1;

        if (!WheelState.WaitForReport(raw, out var initial, timeoutMs: 30000, prompt: true))
        {
            Console.WriteLine("No report from the wheel. Is it switched on and bound to the receiver?");
            return 1;
        }
        Console.WriteLine($"Starting position {initial.SteeringNormalized:+0.000;-0.000} ({initial.Steering}).");
        Console.WriteLine();

        using var log = new InPacketLog(raw);
        var phases = new List<(string Name, PhaseResult Result)>();
        try
        {
            // Reset first: enables the motors and clears effect memory (which
            // fills after ~55-110 creates). Reset also turns the autocentre
            // back on, so it goes before "autocentre off".
            Step(raw, log, "reset / enable motors", WheelProtocol.DeviceControl(WheelProtocol.ControlReset), token);
            Step(raw, log, "device gain full", WheelProtocol.DeviceControl(WheelProtocol.GainFull), token);
            Step(raw, log, "autocentre off", WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOff), token);
            Step(raw, log, "create constant force, index 1, duration FF",
                WheelProtocol.CreateConstant(index, duration: 0xFF), token);
            Step(raw, log, $"magnitude +{force}", WheelProtocol.ConstantParams(index, (sbyte)force), token);
            Step(raw, log, "envelope (all zero, required)", WheelProtocol.ZeroEnvelope(index), token);
            Step(raw, log, "start", WheelProtocol.Start(index), token);
            phases.Add(($"+{force} (expect: rim moves RIGHT, steering rises)", Sample(raw, log, phaseMs, token)));

            if (!token.IsCancellationRequested)
            {
                Step(raw, log, $"magnitude -{force} (live update)", WheelProtocol.ConstantParams(index, (sbyte)-force), token);
                Restart(raw, log, index, token);
                phases.Add(($"-{force} (expect: rim moves LEFT, steering falls)", Sample(raw, log, phaseMs, token)));
            }

            if (!token.IsCancellationRequested)
            {
                Step(raw, log, "magnitude 0", WheelProtocol.ConstantParams(index, 0), token);
                Restart(raw, log, index, token);
                phases.Add(("0 (expect: no push; rim free, autocentre still off)", Sample(raw, log, phaseMs, token)));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error during the test: {ex.Message}");
        }
        finally
        {
            Console.WriteLine();
            Console.WriteLine("Restoring the wheel:");
            SafeStep(raw, log, "stop effect", WheelProtocol.Stop(index));
            SafeStep(raw, log, "stop all effects", WheelProtocol.DeviceControl(WheelProtocol.ControlStopAll));
            SafeStep(raw, log, "free effect", WheelProtocol.Free(index));
            SafeStep(raw, log, "autocentre on", WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOn));
            SafeStep(raw, log, "rumble off", WheelProtocol.RumbleOff());
        }

        Console.WriteLine();
        Console.WriteLine("Results (steering, -1 full left .. +1 full right)");
        Console.WriteLine("-------------------------------------------------");
        foreach (var (name, r) in phases)
        {
            Console.WriteLine($"  {name}");
            Console.WriteLine(r.Reports == 0
                ? $"    no new reports: the rim did not move (held at {r.Start:+0.000;-0.000})"
                : $"    start {r.Start:+0.000;-0.000}  end {r.End:+0.000;-0.000}  " +
                  $"min {r.Min:+0.000;-0.000}  max {r.Max:+0.000;-0.000}  " +
                  $"moved {r.End - r.Start:+0.000;-0.000}  ({r.Reports} reports)");
        }
        if (token.IsCancellationRequested)
            Console.WriteLine("  (stopped early by Ctrl+C)");
        return 0;
    }

    /// <summary>
    /// WheelBridge torque &lt;MM&gt; [ms]: holds one magnitude (-127..127, + = right)
    /// through the same effect output `run` uses, keepalive included.
    /// </summary>
    public static int Torque(RawBackend raw, int magnitude, int ms, CancellationToken token)
    {
        var effect = raw.EffectOutput;
        if (effect is null)
        {
            Console.Error.WriteLine("Ffb.RawForceMode is RumblePacket in the config; set it to Effect.");
            return 1;
        }
        sbyte mm = (sbyte)Math.Clamp(magnitude, -127, 127);
        ms = Math.Clamp(ms, 100, 30_000);
        Console.WriteLine($"Holding magnitude {mm:+0;-0;0} of 127 ({(mm > 0 ? "rim right" : mm < 0 ? "rim left" : "no force")}) " +
                          $"for {ms} ms through the run-time effect output. Ctrl+C stops it.");
        WheelState.WaitForReport(raw, out var start, timeoutMs: 500, prompt: false);

        using var log = new InPacketLog(raw);
        var clock = Stopwatch.StartNew();
        long nextTrace = 0;
        while (clock.ElapsedMilliseconds < ms && !token.IsCancellationRequested)
        {
            raw.SetEffectMagnitude(mm);   // every tick: also the keepalive
            if (clock.ElapsedMilliseconds >= nextTrace)
            {
                raw.TryRead(out var r);
                Console.WriteLine($"  {clock.ElapsedMilliseconds,6} ms  steering {r.SteeringNormalized:+0.000;-0.000}");
                log.PrintPending();
                nextTrace += 250;
            }
            Thread.Sleep(10);
        }
        raw.SetEffectMagnitude(0);
        log.PrintFor(150, CancellationToken.None);
        raw.TryRead(out var end);
        Console.WriteLine($"Steering moved {end.SteeringNormalized - start.SteeringNormalized:+0.000;-0.000} " +
                          $"(setups {effect.Setups}, updates {effect.Updates}, rejections {effect.Rejections}).");
        Console.WriteLine(SignVerdict(mm, end.SteeringNormalized - start.SteeringNormalized));
        Console.WriteLine("Releasing: stop, free, autocentre on.");
        return 0;
    }

    /// <summary>
    /// WheelBridge damper|spring &lt;coef&gt; [ms]: one condition effect played
    /// by the wheel itself, to feel on the bench before a game. The
    /// coefficient is -1..1 (or a raw byte -127..127); positive resists.
    /// Reset, gain, autocentre off, create at index 2, condition block,
    /// start, restarted every 2 s (duration FF), then stop, free and
    /// autocentre on.
    /// </summary>
    public static int Condition(RawBackend raw, byte type, double coefficient, int ms, CancellationToken token,
        double? centre = null, FfbConfig? ffb = null, int count = 1)
    {
        const byte index = EffectForceOutput.WheelDamperIndex;
        count = Math.Clamp(count, 1, 1 + EffectForceOutput.WheelDamperCopyIndexes.Length);
        byte[] indexes = new[] { index }.Concat(EffectForceOutput.WheelDamperCopyIndexes.Take(count - 1)).ToArray();
        if (Math.Abs(coefficient) > 1.0)
            coefficient /= 127.0;
        var block = ConditionBlock.Symmetric(coefficient);
        if (type == WheelProtocol.EffectTypeSpring && centre is { } c)
        {
            // The same conversion Track and Fit use, with Ffb.SpringCentreSign/Scale.
            var b = HybridForce.SpringBlock(WheelProtocol.ToSigned(coefficient), c, 1.0, ffb);
            block = b;
            Console.WriteLine($"Centre {c:+0.00;-0.00} (steering units) -> centre byte {b.Center} " +
                              $"(Ffb.SpringCentreSign {ffb?.SpringCentreSign ?? 1:+0;-0}, SpringCentreScale {ffb?.SpringCentreScale ?? 1:0.###}).");
        }
        ms = Math.Clamp(ms, 500, 120_000);
        string name = type == WheelProtocol.EffectTypeSpring ? "spring" : type == WheelProtocol.EffectTypeDamper ? "damper"
            : type == WheelProtocol.EffectTypeInertia ? "inertia" : "friction";

        Console.WriteLine($"On-wheel {name}: {block}, for {ms} ms" +
                          (count > 1 ? $", {count} identical copies at {string.Join(", ", indexes)}" : "") +
                          ". The autocentre is off meanwhile.");
        Console.WriteLine(type == WheelProtocol.EffectTypeSpring
            ? "Hold the rim well to the other side of the centre, then let go as it starts: it should pull to the centre."
            : "Flick or turn the rim: it should feel heavier the faster it moves, and stop when let go.");
        Console.WriteLine("AC adapter in. Ctrl+C stops it.");

        void Send(byte[] p, int gapMs = 10)
        {
            raw.SendRawPacket(p);
            PrintSent(raw, p);
            Thread.Sleep(gapMs);
        }

        // Where the rim is before the spring acts, for the verdict.
        raw.TryRead(out var first);
        double startSteering = first.SteeringNormalized, lastSteering = startSteering;

        using var log = new InPacketLog(raw);
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlReset), 50);
        Send(WheelProtocol.DeviceControl(WheelProtocol.GainFull));
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOff));
        foreach (byte i in indexes)
        {
            Send(WheelProtocol.CreateCondition(i, type));
            Send(WheelProtocol.Condition(i, block));
            Send(WheelProtocol.Start(i));
        }
        log.PrintPending();

        var clock = Stopwatch.StartNew();
        long nextRestart = 2000, nextTrace = 0;
        while (clock.ElapsedMilliseconds < ms && !token.IsCancellationRequested)
        {
            if (clock.ElapsedMilliseconds >= nextRestart)
            {
                foreach (byte i in indexes)
                {
                    raw.SendRawPacket(WheelProtocol.Stop(i));
                    raw.SendRawPacket(WheelProtocol.Start(i));
                }
                nextRestart += 2000;
            }
            if (clock.ElapsedMilliseconds >= nextTrace)
            {
                raw.TryRead(out var r);
                lastSteering = r.SteeringNormalized;
                Console.WriteLine($"  {clock.ElapsedMilliseconds,6} ms  steering {r.SteeringNormalized:+0.000;-0.000}");
                log.PrintPending();
                nextTrace += 500;
            }
            Thread.Sleep(10);
        }

        if (type == WheelProtocol.EffectTypeSpring && coefficient > 0)
            Console.WriteLine(BenchVerdicts.SpringVerdict(startSteering, lastSteering, centre ?? 0, ffb));

        Console.WriteLine("Releasing: stop, free, autocentre on.");
        foreach (byte i in indexes)
        {
            Send(WheelProtocol.Stop(i), 20);
            Send(WheelProtocol.Free(i), 20);
        }
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOn), 20);
        log.PrintFor(150, CancellationToken.None);
        return 0;
    }

    /// <summary>
    /// WheelBridge autocentre: the wheel's built-in autocentre on, at device
    /// gain 0x40 | round(strength x 63), for the bench (Console mode's
    /// Autocentre source). Ends with the gain back at Ffb.WheelDeviceGain and
    /// the autocentre on, as the wheel is normally left.
    /// </summary>
    public static int Autocentre(RawBackend raw, double strength, int ms, CancellationToken token, FfbConfig ffb)
    {
        strength = Math.Clamp(strength, 0, 1);
        byte gain = ConsoleForce.AutocentreByte(strength);
        ms = Math.Clamp(ms, 500, 120_000);
        Console.WriteLine($"Wheel autocentre at strength {strength:0.00}: device control 00 00 0B {gain:X2}, for {ms} ms.");
        Console.WriteLine("Turn the rim and let go: feel how hard it pulls back. Try 0, 0.5 and 1 to find the range.");
        Console.WriteLine("Whether gain 40 means zero or some minimum is not known yet (PROTOCOL.md 4.0.2). AC adapter in. Ctrl+C stops it.");

        void Send(byte[] p, int gapMs = 10)
        {
            raw.SendRawPacket(p);
            PrintSent(raw, p);
            Thread.Sleep(gapMs);
        }

        using var log = new InPacketLog(raw);
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlReset), 50);
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOn));
        Send(WheelProtocol.DeviceControl(gain));
        log.PrintPending();

        var clock = Stopwatch.StartNew();
        long nextTrace = 0;
        while (clock.ElapsedMilliseconds < ms && !token.IsCancellationRequested)
        {
            if (clock.ElapsedMilliseconds >= nextTrace)
            {
                raw.TryRead(out var r);
                Console.WriteLine($"  {clock.ElapsedMilliseconds,6} ms  steering {r.SteeringNormalized:+0.000;-0.000}");
                log.PrintPending();
                nextTrace += 500;
            }
            Thread.Sleep(10);
        }

        byte restore = (byte)Math.Clamp(ffb.WheelDeviceGain, 0x40, 0x7F);
        Console.WriteLine($"Restoring device gain {restore:X2}, autocentre on.");
        Send(WheelProtocol.DeviceControl(restore), 20);
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOn), 20);
        log.PrintFor(150, CancellationToken.None);
        return 0;
    }

    /// <summary>
    /// WheelBridge centrecheck [coef]: where the wheel's own autocentre and
    /// the bridge's spring (centre 0 plus Ffb.SpringCentreTrim) actually let
    /// the rim rest. For each, alone: the motor pushes the rim to one side
    /// with a gentle constant (index 1) for 800 ms, lets go, and the rest
    /// position is the mean over the last 500 ms of 2 s hands-off; then from
    /// the other side. Prints both and the trim that aligns them.
    /// </summary>
    public static int CentreCheck(RawBackend raw, double coefficient, CancellationToken token, FfbConfig ffb)
    {
        const byte constIndex = 1, springIndex = EffectForceOutput.HybridSpringIndex;
        const sbyte push = 48;   // ~0.38: enough to beat either centring force
        coefficient = Math.Clamp(Math.Abs(coefficient) > 1 ? coefficient / 127.0 : coefficient, 0.1, 1);
        Console.WriteLine("Centre check: the autocentre alone, then the spring alone (coefficient " +
                          $"{coefficient:0.00}, centre byte {HybridForce.CentreToByte(0, ffb)} with SpringCentreTrim {ffb.SpringCentreTrim:0.000}).");
        Console.WriteLine("HANDS OFF the rim throughout: the motor pushes it to each side and lets go. AC adapter in. Ctrl+C stops it.");

        void Send(byte[] p, int gapMs = 15) { raw.SendRawPacket(p); Thread.Sleep(gapMs); }

        double Settle(sbyte direction, Action keepAlive)
        {
            Send(WheelProtocol.ConstantParams(constIndex, direction));
            Send(WheelProtocol.Start(constIndex));
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 800 && !token.IsCancellationRequested) Thread.Sleep(10);
            Send(WheelProtocol.ConstantParams(constIndex, 0));
            Send(WheelProtocol.Stop(constIndex));
            clock.Restart();
            double sum = 0; int n = 0; long nextKeep = 1000;
            while (clock.ElapsedMilliseconds < 2000 && !token.IsCancellationRequested)
            {
                if (clock.ElapsedMilliseconds >= nextKeep) { keepAlive(); nextKeep += 1000; }
                if (clock.ElapsedMilliseconds >= 1500 && raw.TryRead(out var r)) { sum += r.SteeringNormalized; n++; }
                Thread.Sleep(5);
            }
            double rest = n > 0 ? sum / n : double.NaN;
            Console.WriteLine($"  from the {(direction > 0 ? "right" : "left ")}: rests at {rest:+0.000;-0.000}");
            return rest;
        }

        using var log = new InPacketLog(raw);
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlReset), 50);
        Send(WheelProtocol.DeviceControl(WheelProtocol.GainFull));
        Send(WheelProtocol.CreateConstant(constIndex, 0xFF));
        Send(WheelProtocol.ZeroEnvelope(constIndex));

        Console.WriteLine("Native autocentre (spring off):");
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOn));
        double acR = Settle(push, () => { }), acL = Settle((sbyte)-push, () => { });

        Console.WriteLine("Bridge spring at index 7 (autocentre off):");
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOff));
        Send(WheelProtocol.CreateCondition(springIndex, WheelProtocol.EffectTypeSpring));
        Send(WheelProtocol.Condition(springIndex, HybridForce.SpringBlock(WheelProtocol.ToSigned(coefficient), 0, 1.0, ffb)));
        Send(WheelProtocol.Start(springIndex));
        void Restart() { raw.SendRawPacket(WheelProtocol.Stop(springIndex)); raw.SendRawPacket(WheelProtocol.Start(springIndex)); }
        double spR = Settle(push, Restart), spL = Settle((sbyte)-push, Restart);
        log.PrintPending();

        if (!token.IsCancellationRequested)
            Console.WriteLine(BenchVerdicts.CentreCheckVerdict(acR, acL, spR, spL, ffb.SpringCentreTrim));

        Console.WriteLine("Releasing: stop, free, autocentre on.");
        foreach (byte i in new[] { constIndex, springIndex })
        {
            Send(WheelProtocol.Stop(i), 20);
            Send(WheelProtocol.Free(i), 20);
        }
        Send(WheelProtocol.DeviceControl((byte)Math.Clamp(ffb.WheelDeviceGain, 0x40, 0x7F)), 20);
        Send(WheelProtocol.DeviceControl(WheelProtocol.ControlAutocentreOn), 20);
        log.PrintFor(150, CancellationToken.None);
        return 0;
    }

    /// <summary>
    /// The bridge's sign convention, checked end to end on the hardware: a
    /// positive magnitude must move the raw steering value up. The bridge
    /// damper (-k x velocity), the idle spring and the PC-side conditions
    /// all rely on it.
    /// </summary>
    internal static string SignVerdict(sbyte mm, double steeringMoved)
    {
        if (mm == 0 || Math.Abs(steeringMoved) < 0.05)
            return "Sign check: inconclusive (the rim hardly moved; try 24 for 1500 ms with the autocentre off).";
        bool same = Math.Sign(steeringMoved) == Math.Sign(mm);
        return same
            ? "Sign check: OK - a positive magnitude moves the steering value up, as the bridge assumes."
            : "Sign check: OPPOSITE - a positive magnitude moved the steering value DOWN. The bridge damper and " +
              "spring would push with the motion. Please report this.";
    }

    /// <summary>
    /// WheelBridge ffbdemo: a slow sine torque through the full run-time path
    /// (Ffb config window and gains, effect output, keepalive) without vJoy.
    /// </summary>
    public static int Demo(RawBackend raw, int amplitude, double periodSeconds, int seconds, CancellationToken token)
    {
        if (raw.EffectOutput is null)
        {
            Console.Error.WriteLine("Ffb.RawForceMode is RumblePacket in the config; set it to Effect.");
            return 1;
        }
        double amp = Math.Clamp(amplitude, 1, 127) / 127.0;
        periodSeconds = Math.Clamp(periodSeconds, 0.5, 30);
        seconds = Math.Clamp(seconds, 1, 600);
        Console.WriteLine($"Sine torque, amplitude {amp:0.00} of full scale, period {periodSeconds:0.0} s, for {seconds} s.");
        Console.WriteLine("Goes through Ffb.MinForcePercent/MaxForcePercent/OutputSmoothing like `run` does.");
        Console.WriteLine("AC adapter in, space around the wheel. Ctrl+C stops it.");

        using var log = new InPacketLog(raw);
        var clock = Stopwatch.StartNew();
        long nextTrace = 0;
        while (clock.Elapsed.TotalSeconds < seconds && !token.IsCancellationRequested)
        {
            double torque = amp * Math.Sin(2 * Math.PI * clock.Elapsed.TotalSeconds / periodSeconds);
            raw.SetForce(torque);
            if (clock.ElapsedMilliseconds >= nextTrace)
            {
                raw.TryRead(out var r);
                Console.WriteLine($"  {clock.Elapsed.TotalSeconds,5:0.0} s  torque {torque:+0.00;-0.00}  " +
                                  $"magnitude {raw.EffectOutput.LastMagnitude,4}  steering {r.SteeringNormalized:+0.000;-0.000}");
                log.PrintPending();
                nextTrace += 250;
            }
            Thread.Sleep(10);   // ~100 Hz, as run's FFB loop
        }
        raw.SetForce(0);
        log.PrintFor(150, CancellationToken.None);
        var e = raw.EffectOutput;
        Console.WriteLine($"Done (setups {e.Setups}, updates {e.Updates}, rejections {e.Rejections}). " +
                          "Releasing: stop, free, autocentre on.");
        return 0;
    }

    // -----------------------------------------------------------------------

    private readonly record struct PhaseResult(double Start, double End, double Min, double Max, int Reports);

    private static PhaseResult Sample(RawBackend raw, InPacketLog log, int ms, CancellationToken token)
    {
        raw.TryRead(out var first);
        uint sequence = first.Sequence;
        double start = first.SteeringNormalized, last = start, min = start, max = start;
        int reports = 0;
        var clock = Stopwatch.StartNew();
        long nextTrace = 0;
        Console.Write("    trace:");
        while (clock.ElapsedMilliseconds < ms && !token.IsCancellationRequested)
        {
            if (raw.TryRead(out var r))
            {
                last = r.SteeringNormalized;
                min = Math.Min(min, last);
                max = Math.Max(max, last);
                if (r.Sequence != sequence) { reports++; sequence = r.Sequence; }
            }
            if (clock.ElapsedMilliseconds >= nextTrace)
            {
                Console.Write($" {last:+0.00;-0.00}");
                nextTrace += 100;
            }
            Thread.Sleep(5);
        }
        Console.WriteLine();
        log.PrintPending();   // ACKs and state reports that arrived during the phase
        return new PhaseResult(start, last, min, max, reports);
    }

    /// <summary>
    /// Stop + start, which restarts the effect's duration timer (a start
    /// while playing does not, per x360wheel-ffb).
    /// </summary>
    private static void Restart(RawBackend raw, InPacketLog log, byte index, CancellationToken token)
    {
        Step(raw, log, "stop", WheelProtocol.Stop(index), token);
        Step(raw, log, "start", WheelProtocol.Start(index), token);
    }

    private static void Step(RawBackend raw, InPacketLog log, string what, byte[] packet, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return;
        raw.SendRawPacket(packet);
        Console.WriteLine($"  {what}");
        PrintSent(raw, packet);
        log.PrintFor(150, token);
    }

    private static void SafeStep(RawBackend raw, InPacketLog log, string what, byte[] packet)
    {
        try
        {
            raw.SendRawPacket(packet);
            Console.WriteLine($"  {what}");
            PrintSent(raw, packet);
            log.PrintFor(120, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  {what}: FAILED ({ex.Message})");
        }
    }

    private static void PrintSent(RawBackend raw, byte[] requested)
    {
        byte[] sent = raw.LastSent ?? requested;
        string toggled = sent.AsSpan().SequenceEqual(requested) ? "" : "   (repeat: toggle bit 7 of byte 4 set)";
        Console.WriteLine($"    > {WheelProtocol.Hex(sent)}{toggled}");
    }

    /// <summary>
    /// Collects IN packets from the reader thread and prints the non-input
    /// ones (ACKs, state reports) with the time since the last send.
    /// </summary>
    private sealed class InPacketLog : IDisposable
    {
        private readonly RawBackend _raw;
        private readonly Action<string>? _previous;
        private readonly ConcurrentQueue<(long Ticks, byte[] Data)> _queue = new();
        private long _since = Stopwatch.GetTimestamp();
        private int _inputReports;

        public InPacketLog(RawBackend raw)
        {
            _raw = raw;
            _previous = raw.PacketTap;
            raw.PacketTap = hex =>
            {
                _queue.Enqueue((Stopwatch.GetTimestamp(), Convert.FromHexString(hex)));
                _previous?.Invoke(hex);
            };
        }

        public void Dispose() => _raw.PacketTap = _previous;

        /// <summary>Prints what arrives during the next <paramref name="ms"/> milliseconds.</summary>
        public void PrintFor(int ms, CancellationToken token)
        {
            _since = Stopwatch.GetTimestamp();
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < ms && !token.IsCancellationRequested)
            {
                PrintPending();
                Thread.Sleep(5);
            }
            PrintPending();
        }

        /// <summary>Prints queued non-input packets and a count of input reports.</summary>
        public void PrintPending()
        {
            while (_queue.TryDequeue(out var item))
            {
                string? what = WheelProtocol.DescribeIn(item.Data);
                if (what is null)
                {
                    _inputReports++;
                    continue;
                }
                double ms = Stopwatch.GetElapsedTime(_since, item.Ticks).TotalMilliseconds;
                Console.WriteLine($"    < {ms,5:+0;-0}ms {WheelProtocol.Hex(item.Data.AsSpan(0, Math.Min(item.Data.Length, 12)))}   {what}");
            }
            if (_inputReports > 0)
            {
                Console.WriteLine($"    < ({_inputReports} input report(s))");
                _inputReports = 0;
            }
        }
    }
}
