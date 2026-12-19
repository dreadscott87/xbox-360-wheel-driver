using System.Runtime.InteropServices;
using X360WheelBridge;
using X360WheelBridge.Diagnostics;
using X360WheelBridge.VirtualPad;
using X360WheelBridge.Wheel;

Console.OutputEncoding = System.Text.Encoding.UTF8;
try { Console.Title = "WheelBridge X360"; } catch { /* no console window (redirected) */ }
// A click in the window must not pause the bridge (and, through vJoy's FFB
// callback, the game). Best effort; see Native/ConsoleMode.cs.
X360WheelBridge.Native.ConsoleMode.DisableQuickEdit();

var arguments = args.ToList();
string command = arguments.FirstOrDefault(a => !a.StartsWith('-')) ?? "run";
if (arguments.Count > 0 && !arguments[0].StartsWith('-'))
    arguments.RemoveAt(0);

bool HasFlag(string name) => arguments.RemoveAll(a =>
    a.Equals("--" + name, StringComparison.OrdinalIgnoreCase)) > 0;

string? Option(string name)
{
    int index = arguments.FindIndex(a => a.Equals("--" + name, StringComparison.OrdinalIgnoreCase));
    if (index < 0 || index + 1 >= arguments.Count)
        return null;
    string value = arguments[index + 1];
    arguments.RemoveRange(index, 2);
    return value;
}

if (command is "version" || args.Any(a => a.Equals("--version", StringComparison.OrdinalIgnoreCase)))
{
    Console.WriteLine($"WheelBridge X360 {AppVersion.Text}");
    return 0;
}

if (command is "help" or "--help" or "-h" or "/?")
{
    PrintUsage();
    return 0;
}

string? configOption = Option("config");
bool verboseFlag = HasFlag("verbose");
bool deepFlag = HasFlag("deep");
bool interactiveFlag = HasFlag("interactive");
bool rightChannelFlag = HasFlag("right");
string? backendOption = Option("backend");
string? dumpInOption = Option("dump-in");
bool latencyFlag = HasFlag("latency");
string? padRumbleLogOption = Option("pad-rumble-log");
bool noFfbFlag = HasFlag("no-ffb");

AppConfig config;
string configPath;
try
{
    config = AppConfig.Load(configOption, out configPath);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Could not read the config file: {ex.Message}");
    return 1;
}

if (verboseFlag)
    config.Verbose = true;
if (backendOption is not null)
{
    if (!Enum.TryParse<WheelBackendKind>(backendOption, ignoreCase: true, out var parsed))
    {
        Console.Error.WriteLine($"Unknown backend '{backendOption}'. Use XInput, Raw or Auto.");
        return 1;
    }
    config.Backend = parsed;
}
if (noFfbFlag)
{
    // run --no-ffb: the wheel's motor stays idle, so a capture is only what
    // the game asked for. Direct with no on-wheel conditions and no texture;
    // the constant effect is held at 0.
    config.Ffb.Mode = FfbMode.Direct;
    config.Ffb.WheelDamper = 0;
    config.Ffb.WheelFriction = 0;
    config.Ffb.NativeConditions = false;
    config.Ffb.RumbleMode = RumbleMode.Off;
    config.Ffb.ShiftKick = false;
    config.Ffb.Impact = false;
    config.Telemetry.Enabled = false;
}
config.Validate();

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

// Closing the console window (CTRL_CLOSE_EVENT, SIGHUP to .NET) or logging
// off (SIGTERM) used to kill the bridge without the wheel shutdown, leaving
// the effect running until it timed out. Windows allows a few seconds after
// these; hold the handler until the backend has been disposed, so the wheel
// gets the same stop / free / autocentre-on sequence as after Ctrl+C.
using var cleanExit = new ManualResetEventSlim(false);
void OnCloseSignal(PosixSignalContext context)
{
    context.Cancel = true;
    try { cancellation.Cancel(); } catch (ObjectDisposedException) { return; }
    try { cleanExit.Wait(TimeSpan.FromSeconds(3)); } catch (ObjectDisposedException) { }
}
PosixSignalRegistration? TrySignal(PosixSignal signal)
{
    try { return PosixSignalRegistration.Create(signal, OnCloseSignal); }
    catch (Exception) { return null; }   // best effort: Ctrl+C still works
}
using var closeSignal = TrySignal(PosixSignal.SIGHUP);
using var termSignal = TrySignal(PosixSignal.SIGTERM);

switch (command.ToLowerInvariant())
{
    case "info":
        return Commands.Info(config, configPath);

    case "exports":
        return ExportScan.Run();

    case "init":
        return WriteDefaultConfig(configOption ?? AppConfig.DefaultPath);

    case "monitor":
        if (HasFlag("buttons"))
            return WithBackend(backend => Commands.ButtonEvents(backend, cancellation.Token));
        return WithBackend(backend => Commands.Monitor(backend, cancellation.Token, verboseFlag));

    case "discover":
        return WithBackend(backend => MotorDiscovery.Run(config, backend, deepFlag, interactiveFlag));

    case "characterize":
    case "characterise":
        return WithBackend(backend => Commands.Characterize(backend, rightChannelFlag));

    case "force":
    {
        if (arguments.Count < 2 ||
            !byte.TryParse(arguments[0], out byte left) ||
            !byte.TryParse(arguments[1], out byte right))
        {
            Console.Error.WriteLine("Usage: WheelBridge force <left 0-255> <right 0-255> [duration-ms]");
            return 1;
        }
        int duration = arguments.Count > 2 && int.TryParse(arguments[2], out int d) ? d : 2000;
        return WithBackend(backend => Commands.Force(backend, left, right, duration));
    }

    case "send":
    {
        string? gapText = Option("gap");
        bool unsafeFlag = HasFlag("unsafe");
        int gap = gapText is not null && int.TryParse(gapText, out int g) ? Math.Clamp(g, 0, 10_000) : 300;
        var packets = arguments.Where(a => !a.StartsWith("--")).ToList();
        return WithRawBackend(raw => FfbCommands.Send(raw, packets, gap, unsafeFlag, cancellation.Token));
    }

    case "ffbtest":
    {
        string? forceText = Option("force");
        string? msText = Option("ms");
        int force = forceText is not null && int.TryParse(forceText, out int f) ? Math.Abs(f) : 32;
        int ms = msText is not null && int.TryParse(msText, out int m) ? m : 1500;
        return WithRawBackend(raw => FfbCommands.FfbTest(raw, force, ms, cancellation.Token));
    }

    case "damper":
    case "spring":
    {
        bool isSpring = command.Equals("spring", StringComparison.OrdinalIgnoreCase);
        static bool Num(string text, out double value) => double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out value);
        double coef = 0.3;   // gentle by default, so a wrong sign is not violent
        if (arguments.Count >= 1 && !Num(arguments[0], out coef))
        {
            Console.Error.WriteLine($"Usage: WheelBridge {command.ToLowerInvariant()} [coefficient 0..1, or -127..127; default 0.3] [ms]" +
                                    (isSpring ? " [centre -1..1, steering units]" : " [count 1-3: identical dampers stacked]"));
            return 1;
        }
        int ms = arguments.Count > 1 && int.TryParse(arguments[1], out int t) ? t : 10_000;
        double? centre = isSpring && arguments.Count > 2 && Num(arguments[2], out double c) ? Math.Clamp(c, -1, 1) : null;
        int count = !isSpring && arguments.Count > 2 && int.TryParse(arguments[2], out int n) ? Math.Clamp(n, 1, 3) : 1;
        byte type = isSpring ? WheelProtocol.EffectTypeSpring : WheelProtocol.EffectTypeDamper;
        return WithRawBackend(raw => FfbCommands.Condition(raw, type, coef, ms, cancellation.Token, centre, config.Ffb, count));
    }

    case "autocentre":
    case "autocenter":
    {
        double strength = 0.5;
        if (arguments.Count >= 1 && !double.TryParse(arguments[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out strength))
        {
            Console.Error.WriteLine("Usage: WheelBridge autocentre <strength 0..1> [ms]   (the wheel's own autocentre, device gain 40|n)");
            return 1;
        }
        int ms = arguments.Count > 1 && int.TryParse(arguments[1], out int t) ? t : 10_000;
        return WithRawBackend(raw => FfbCommands.Autocentre(raw, strength, ms, cancellation.Token, config.Ffb));
    }

    case "preset":
    case "presets":
    {
        if (arguments.Count < 1)
        {
            Console.WriteLine("Presets: " + string.Join(", ", Presets.Names()) + "   (WheelBridge preset <name or file.json>)");
            return 0;
        }
        string? text = Presets.Find(arguments[0]);
        if (text is null)
        {
            Console.Error.WriteLine($"No preset \"{arguments[0]}\". Presets: {string.Join(", ", Presets.Names())}.");
            return 1;
        }
        string target = configOption ?? configPath;
        try
        {
            int keys = Presets.Apply(target, text, out string backup);
            Console.WriteLine($"Applied preset {arguments[0]} ({keys} settings) to {target}" +
                              (backup.Length > 0 ? $"; the old file is {backup}." : "."));
            Console.WriteLine("Restart the bridge (run) for it to take effect. Your other settings are unchanged.");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Preset not applied: {ex.Message}");
            return 1;
        }
    }

    case "centrecheck":
    case "centercheck":
    {
        double coef = 0.5;
        if (arguments.Count >= 1 && !double.TryParse(arguments[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out coef))
        {
            Console.Error.WriteLine("Usage: WheelBridge centrecheck [spring coefficient 0..1, default 0.5]");
            return 1;
        }
        return WithRawBackend(raw => FfbCommands.CentreCheck(raw, coef, cancellation.Token, config.Ffb));
    }

    case "torque":
    {
        if (arguments.Count < 1 || !int.TryParse(arguments[0], out int mm))
        {
            Console.Error.WriteLine("Usage: WheelBridge torque <magnitude -127..127> [ms]   (+ = rim right)");
            return 1;
        }
        int ms = arguments.Count > 1 && int.TryParse(arguments[1], out int t) ? t : 2000;
        return WithRawBackend(raw => FfbCommands.Torque(raw, mm, ms, cancellation.Token));
    }

    case "ffbdemo":
    {
        string? forceText = Option("force");
        string? secondsText = Option("seconds");
        string? periodText = Option("period");
        int amplitude = forceText is not null && int.TryParse(forceText, out int f) ? Math.Abs(f) : 32;
        int seconds = secondsText is not null && int.TryParse(secondsText, out int sec) ? sec : 20;
        double period = periodText is not null && double.TryParse(periodText,
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double per) ? per : 4.0;
        return WithRawBackend(raw => FfbCommands.Demo(raw, amplitude, period, seconds, cancellation.Token));
    }

    case "run":
        return Run();

    case "rumblelog-summary":
    {
        string? file = arguments.FirstOrDefault(a => !a.StartsWith("--"));
        if (file is null || !File.Exists(file))
        {
            Console.Error.WriteLine("Usage: WheelBridge rumblelog-summary <file>  (a run --pad-rumble-log capture)");
            return 1;
        }
        Console.WriteLine(RumbleLogSummary.Summarise(File.ReadLines(file)));
        return 0;
    }

    default:
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return 1;
}

// ---------------------------------------------------------------------------

int WithBackend(Func<IWheelBackend, int> action)
{
    var backend = OpenBackend(config);
    if (backend is null)
        return 1;

    try
    {
        return action(backend);
    }
    finally
    {
        backend.Dispose();
        cleanExit.Set();
    }
}

int WithRawBackend(Func<RawBackend, int> action)
{
    if (config.Backend == WheelBackendKind.XInput)
    {
        Console.Error.WriteLine("This command needs the raw (WinUSB) backend; drop --backend XInput.");
        return 1;
    }
    config.Backend = WheelBackendKind.Raw;
    return WithBackend(backend => backend is RawBackend raw
        ? action(raw)
        : Fail("This command needs the raw (WinUSB) backend."));

    static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}

int Run()
{
    try { return RunBridge(); }
    finally { cleanExit.Set(); }   // the backend is disposed by now
}

int RunBridge()
{
    var backend = OpenBackend(config);
    if (backend is null)
        return 1;

    using (backend)
    {
        using var feeder = new VJoyFeeder(config.VJoyDeviceId);
        if (!feeder.Acquire(out string error))
        {
            Console.Error.WriteLine($"vJoy: {error}");
            Console.Error.WriteLine("Run 'WheelBridge info' for a full check of the setup.");
            return 1;
        }

        // Optional virtual Xbox 360 controller for game menus. Never fatal.
        IVirtualPad? pad = null;
        string padStatus = "off (Pad.Mode)";
        if (config.Pad.Mode != PadMode.Off && backend is not RawBackend)
        {
            padStatus = "not needed - on the XInput backend the wheel itself is an XInput pad";
        }
        else if (config.Pad.Mode != PadMode.Off)
        {
            pad = ViGEmPad.TryCreate(out string padMessage);
            padStatus = pad is null
                ? $"none - {padMessage} Carrying on without it."
                : $"virtual Xbox 360 controller, {config.Pad.Mode}, " +
                  PadMapper.DescribeMask(PadMapper.ButtonMask(config.Pad.Buttons, config.Pad.Mode, out var unknownButtons)) +
                  (unknownButtons.Count > 0 ? $" (ignored unknown Pad.Buttons: {string.Join(", ", unknownButtons)})" : "") +
                  (config.Pad.ToggleChord ? $"; hold Back+Start {config.Pad.ToggleHoldMs} ms to toggle" : "") +
                  (config.Pad.ForwardRumble ? "; game rumble forwarded" : "");
        }

        BridgeRunner runner;
        try
        {
            runner = new BridgeRunner(config, backend, feeder, pad) { NoForce = noFfbFlag };
        }
        catch (InvalidOperationException ex)
        {
            pad?.Dispose();
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        using (runner)
        {
            Console.WriteLine();
            Console.WriteLine($"WheelBridge X360 {AppVersion.Text}");
            Console.WriteLine($"Config: {configPath}{(File.Exists(configPath) ? "" : "  (not present, using defaults - 'init' writes one)")}");
            Console.WriteLine($"Wheel:  {backend.Name} - {backend.Description}");
            if (dumpInOption is not null)
            {
                if (backend is RawBackend dumping)
                {
                    Console.WriteLine(dumping.DumpPath is { } dumpPath
                        ? $"Dump:   every IN and OUT packet to {dumpPath}"
                        : $"Dump:   could not open {dumpInOption}: {dumping.DumpError}");
                }
                else
                {
                    Console.WriteLine("Dump:   --dump-in needs the raw backend; ignored.");
                }
            }
            if (padRumbleLogOption is not null)
                Console.WriteLine(runner.StartPadRumbleLog(padRumbleLogOption));
            if (noFfbFlag)
                Console.WriteLine("Force:  --no-ffb: the wheel's motor stays idle (constant 0, no on-wheel damper, friction or game conditions, no texture).");
            Console.WriteLine($"vJoy:   device {feeder.DeviceId}, {feeder.ButtonCount} buttons, " +
                              $"force feedback {(feeder.HasFfb ? "enabled" : "DISABLED")}");
            Console.WriteLine($"Pad:    {padStatus}");
            Console.WriteLine($"Input:  button debounce {(config.Input.ButtonDebounceMs > 0 ? config.Input.ButtonDebounceMs + " ms" : "off")}; " +
                              $"steering lead {(config.Input.SteerLeadMs > 0 ? $"{config.Input.SteerLeadMs:0} ms (Input.SteerLeadMs, capped at 0.08)" : "off")}; " +
                              $"steer curve {(config.Input.SteerCurve == 1.0 || config.Input.SteerCurveMix <= 0 ? "linear" : $"{config.Input.SteerCurve:0.##} mix {config.Input.SteerCurveMix:0.##} (centre gain {X360WheelBridge.Wheel.SteeringCurve.CentreGain(config.Input.SteerCurve, config.Input.SteerCurveMix):0.##}, after the lead, vJoy only)")}");
            Console.WriteLine($"Axes:   steering {config.SteeringAxis}, throttle {config.ThrottleAxis}, " +
                              $"brake {config.BrakeAxis}" +
                              (config.CombinedPedalsAxis.Equals("none", StringComparison.OrdinalIgnoreCase)
                                  ? "" : $", combined {config.CombinedPedalsAxis}") +
                              $"; buttons as axes: {runner.ButtonAxesDescription}");
            if (latencyFlag)
            {
                runner.EnableLatency();
                Console.WriteLine("Latency: a summary line every second, ms median/p95: in->vjoy (report received -> " +
                                  "steering axis written), ffb->out (vJoy constant update -> 08 01 written), out->ack " +
                                  "(effect packet -> ACK), in-interval (between reports), write (WritePipe blocking), " +
                                  "loop (steering change -> game force change, 10 s cross-correlation; radio not included).");
            }
            Console.WriteLine($"Force:   {runner.ModeDescription}");
            Console.WriteLine($"Damping: {runner.DampingDescription}");
            Console.WriteLine($"Telemetry: {runner.TelemetryDescription}");
            if (backend is RawBackend { EffectOutput: not null })
                Console.WriteLine($"Slots:  {EffectForceOutput.DescribeSlots(config.Ffb)}");
            foreach (string problem in runner.ButtonAxisProblems)
                Console.WriteLine($"        Input.ButtonAxes: {problem}");
            if (backend is RawBackend { EffectOutput: not null })
                Console.WriteLine($"Force:  wheel force feedback motor (constant-force effect), device gain " +
                                  $"0x{config.Ffb.WheelDeviceGain:X2}, wheel autocentre " +
                                  $"{(config.Ffb.KeepWheelAutocentreInUse ? "kept on" : "off while bridging")}, " +
                                  $"rumble {(config.Ffb.RumbleMode == RumbleMode.Off ? "off" : $"{config.Ffb.RumbleMode} x{config.Ffb.RumbleGain:0.##}")}");
            else if (backend is RawBackend raw)
                Console.WriteLine($"Force:  rumble packet {raw.ForcePacketDescription}  mode {config.Ffb.OutputMode} (vibration only)");
            else
                Console.WriteLine($"Force:  vibration channels, mode {config.Ffb.OutputMode} (XInput: rumble only, " +
                                  "no steering torque - use the raw backend for real force feedback)");

            if (!feeder.HasFfb)
            {
                Console.WriteLine();
                Console.WriteLine("Warning: force feedback is not enabled on this vJoy device, so games");
                Console.WriteLine("         cannot send any forces. Turn it on in vJoyConf.");
            }

            Console.WriteLine();
            Console.WriteLine("Bridging. Point the game at the vJoy device. Ctrl+C to stop.");
            Console.WriteLine();

            runner.Run(cancellation.Token);
        }
        pad?.Dispose();
    }

    // The run loop wrote through the non-blocking console; let it finish
    // before writing directly again, without waiting on a stuck window.
    Out.Flush();
    Console.WriteLine();
    Console.WriteLine("Stopped.");
    return 0;
}

IWheelBackend? OpenBackend(AppConfig cfg)
{
    var errors = new List<string>();

    if (cfg.Backend is WheelBackendKind.Raw or WheelBackendKind.Auto)
    {
        var raw = RawBackend.Open(cfg.RawPadIndex, cfg.Ffb, out string rawError,
            command.Equals("run", StringComparison.OrdinalIgnoreCase) ? dumpInOption : null);
        if (raw is not null)
        {
            return raw;   // it lights its own player LED on open and on every reconnect
        }
        errors.Add(rawError);

        if (cfg.Backend == WheelBackendKind.Raw)
        {
            Console.Error.WriteLine("Raw backend: " + rawError);
            return null;
        }
    }

    if (cfg.Backend is WheelBackendKind.XInput or WheelBackendKind.Auto)
    {
        var xinput = XInputBackend.Open(cfg.XInputUserIndex, cfg.RequireWheelSubtype, cfg.Ffb, out string xError);
        if (xinput is not null)
            return xinput;
        errors.Add(xError);
    }

    Console.Error.WriteLine("Could not open the wheel:");
    foreach (string error in errors.Where(e => !string.IsNullOrWhiteSpace(e)))
        Console.Error.WriteLine("  " + error);
    Console.Error.WriteLine();
    Console.Error.WriteLine("Run 'WheelBridge info' for a full check of the setup.");
    return null;
}

int WriteDefaultConfig(string path)
{
    if (File.Exists(path))
    {
        Console.Write($"{path} already exists. Overwrite? [y/N] ");
        if (!(Console.ReadLine() ?? "").Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Left it alone.");
            return 0;
        }
    }

    new AppConfig().Save(path);
    Console.WriteLine($"Wrote default config to {path}");
    return 0;
}

void PrintUsage()
{
    Console.Write($"WheelBridge X360 {AppVersion.Text} ");
    Console.WriteLine("""
        - for the Xbox 360 Wireless Racing Wheel, on Windows

        Usage: WheelBridge <command> [options]

        Commands:
          run                Bridge the wheel to the vJoy device (default).
          info               Check XInput, the receiver, and vJoy, and report problems.
          rumblelog-summary <file>
                             Summarise a run --pad-rumble-log capture: rate,
                             motor ranges, overlap, steering correlation, steps.
          exports            Dump XInput's export table, including unnamed ordinals.
          init               Write a config file full of defaults.
          monitor            Show live input from the wheel.
          discover           Search for an output command that drives the wheel's motor.
          characterize       Sweep one force channel to learn what its values mean.
          force <l> <r> [ms] Drive the force channels directly.
          send <hex> [...]   Raw mode: send 12-byte packets (e.g. 00000B7F), print the
                             wheel's replies. Dangerous packets are refused.
          ffbtest            Raw mode: gentle constant-force test (+N, -N, 0) using the
                             wheel's effect-upload protocol, with position trace.
          autocentre <s> [ms]
                             Raw mode: the wheel's own autocentre at strength 0..1
                             (device gain 40|n), default 10 s. For Console mode.
          preset [name]      Apply a tuning preset (baseline, more-fight, light, or a
                             .json file) to the config; no name lists them.
          centrecheck [c]    Raw mode, hands off: where the wheel's autocentre and the
                             bridge's spring each let the rim rest (pushed from each
                             side), and the Ffb.SpringCentreTrim that aligns them.
          torque <m> [ms]    Raw mode: hold magnitude m (-127..127, + = right) through
                             the same force output 'run' uses.
          ffbdemo            Raw mode: slow sine torque through the full 'run' force
                             path (config window, keepalive) - no vJoy needed.
          damper [c] [ms] [n]
                             Raw mode: a damper played by the wheel itself, coefficient
                             0..1 (or -127..127, default 0.3), default 10 s; n = 1-3
                             identical copies, to feel whether stacking adds damping.
          spring [c] [ms] [centre]
                             The same with an on-wheel spring centred at centre
                             (-1..1 steering units, default 0), converted as Hybrid
                             does. Ends with a verdict: OK, mirrored, or the scale.

        Options:
          --version          Print the version and exit (also: version).
          --config <path>    Config file to use.
          --backend <kind>   XInput, Raw or Auto - overrides the config file.
          --verbose          Log every force feedback packet the game sends;
                             monitor (raw): print every USB packet received.
          --buttons          monitor (raw): print only button changes, from every
                             input report, plus non-status packets.
          --dump-in <file>   run (raw): append every IN packet (raw, before any
                             parsing) and OUT packet to <file>, timestamped.
          --latency          run: print where the loop's time goes, once a second
                             (input path, output path, ACK round trip, report
                             interval, write time, loop estimate).
          --pad-rumble-log <file>
                             run: write every rumble notification the virtual pad
                             gets (large, small, LED, slot) with the steering and
                             pedals at that moment, to a CSV. Needs Pad.Mode.
          --no-ffb           run: keep the wheel's motor idle (for a pure capture).
          --deep             discover: also try undocumented command bytes.
          --interactive      discover: ask after each candidate whether you felt it.
          --right            characterize: sweep the right channel instead of the left.
          --gap <ms>         send: wait and listen this long after each packet (300).
          --unsafe           send: allow packets on the danger list (power-off, resets).
          --force <n>        ffbtest: magnitude 1-127 (32).
          --ms <ms>          ffbtest: length of each phase, 200-2000 (1500).
          --force <n>        ffbdemo: sine amplitude 1-127 (32).
          --seconds <s>      ffbdemo: how long to run (20).
          --period <s>       ffbdemo: sine period in seconds (4).

        Start with 'WheelBridge info'.
        """);
}
