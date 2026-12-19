using System.Diagnostics;
using X360WheelBridge.Native;
using X360WheelBridge.VirtualPad;
using X360WheelBridge.Wheel;

namespace X360WheelBridge.Diagnostics;

public static class Commands
{
    /// <summary>Reports on everything the bridge depends on.</summary>
    public static int Info(AppConfig config, string configPath)
    {
        Console.WriteLine();
        Console.WriteLine("WheelBridge X360 - system check");
        Console.WriteLine("===============================");
        Console.WriteLine();
        Console.WriteLine($"Config file: {configPath}{(File.Exists(configPath) ? "" : "  (not present, using defaults)")}");
        Console.WriteLine($"             looked in --config, then {AppConfig.DefaultPath}, then config.json next to the exe (portable)");
        Console.WriteLine($"Backend setting: {config.Backend}");
        Console.WriteLine();

        ReportXInput();
        Console.WriteLine();
        ReportReceivers();
        Console.WriteLine();
        ReportVJoy(config);
        ReportVirtualPad(config);
        return 0;
    }

    private static void ReportXInput()
    {
        Console.WriteLine("XInput slots");
        Console.WriteLine("------------");
        bool any = false;
        for (int i = 0; i < XInput.MaxUsers; i++)
        {
            if (!XInput.TryGetState(i, out _))
            {
                Console.WriteLine($"  slot {i}: empty");
                continue;
            }

            any = true;
            XInput.TryGetCapabilities(i, out var caps);
            string battery = XInput.TryGetBattery(i, out var b) ? XInput.DescribeBattery(b) : "unknown";
            var subType = (XInputSubType)caps.SubType;
            string note = subType == XInputSubType.Wheel ? "  <- reports as a racing wheel" : "";
            Console.WriteLine($"  slot {i}: connected, subtype {subType} (0x{caps.SubType:X2}), " +
                              $"flags 0x{caps.Flags:X4}, battery {battery}{note}");
        }

        if (!any)
        {
            Console.WriteLine();
            Console.WriteLine("  Nothing is connected. Plug in the receiver, press its round button,");
            Console.WriteLine("  then hold the wheel's connect button until the lights sync.");
            Console.WriteLine("  If the receiver itself has no driver, see the README (clone receivers");
            Console.WriteLine("  need the driver picked by hand).");
        }
    }

    private static void ReportReceivers()
    {
        Console.WriteLine("Wireless receivers on the USB bus");
        Console.WriteLine("---------------------------------");
        var receivers = RawBackend.FindReceivers();
        if (receivers.Count == 0)
        {
            Console.WriteLine("  None found (looked for VID 045E, PID 0719 and 0291).");
            return;
        }

        foreach (var r in receivers)
        {
            Console.WriteLine($"  {r.Name}");
            Console.WriteLine($"    Instance:  {r.InstanceId}");
            Console.WriteLine($"    Driver:    {r.Service ?? "none"}");
            if (r.RegisteredGuids.Count > 0)
                Console.WriteLine($"    Interface GUIDs: {string.Join(", ", r.RegisteredGuids.Select(g => g.ToString("B")))}");
            Console.WriteLine($"    WinUSB path: {r.WinUsbPath ?? "none"}");
        }

        Console.WriteLine();
        var probe = RawBackend.Open(0, new FfbConfig(), out string error);
        if (probe is not null)
        {
            Console.WriteLine("  WinUSB access: available (raw mode is usable)");
            Console.WriteLine($"    {probe.Description}");
            probe.Dispose();
        }
        else
        {
            Console.WriteLine("  WinUSB access: not available");
            foreach (string line in error.Split(Environment.NewLine))
                Console.WriteLine($"    {line}");
        }
    }

    private static void ReportVirtualPad(AppConfig config)
    {
        Console.WriteLine();
        Console.WriteLine($"Virtual Xbox 360 controller (Pad.Mode = {config.Pad.Mode}):");
        bool ok = ViGEmPad.Probe(out string message);
        Console.WriteLine($"  {(ok ? "ok" : "--")}  {message}");
        if (!ok && config.Pad.Mode != PadMode.Off)
            Console.WriteLine("      Optional: without it the bridge runs as before, but game menus that only take an " +
                              "XInput pad need the mouse. tools\\wheel-setup.ps1 offers to install it.");
    }

    private static void ReportVJoy(AppConfig config)
    {
        Console.WriteLine("vJoy");
        Console.WriteLine("----");
        try
        {
            VJoy.EnsureResolverInstalled();
            if (!VJoy.vJoyEnabled())
            {
                Console.WriteLine("  The driver is installed but not enabled, or not installed at all.");
                Console.WriteLine("  Install vJoy 2.2.2.0 and enable it - see the README.");
                return;
            }

            Console.WriteLine($"  Version: {VJoy.FormatVersion(VJoy.GetvJoyVersion())}");
            Console.WriteLine($"  Product: {VJoy.ProductString} by {VJoy.ManufacturerString}");
            VJoy.vJoyFfbCap(out bool ffbCapable);
            Console.WriteLine($"  Driver force feedback support: {(ffbCapable ? "yes" : "no")}");

            uint id = config.VJoyDeviceId;
            var status = VJoy.GetVJDStatus(id);
            Console.WriteLine();
            Console.WriteLine($"  Device {id}: {status}");
            if (status == VjdStat.Miss)
            {
                Console.WriteLine("    This device does not exist. Open vJoyConf and enable it.");
                return;
            }

            Console.WriteLine($"    Buttons: {VJoy.GetVJDButtonNumber(id)}   " +
                              $"Discrete POVs: {VJoy.GetVJDDiscPovNumber(id)}   " +
                              $"Continuous POVs: {VJoy.GetVJDContPovNumber(id)}");
            Console.WriteLine($"    Force feedback enabled: {(VJoy.IsDeviceFfb(id) ? "yes" : "no")}");

            Console.Write("    Axes present:");
            foreach (uint usage in new[] { HidUsage.X, HidUsage.Y, HidUsage.Z, HidUsage.RX, HidUsage.RY, HidUsage.RZ, HidUsage.SL0, HidUsage.SL1 })
                if (VJoy.GetVJDAxisExist(id, usage))
                    Console.Write($" {HidUsage.Name(usage)}");
            Console.WriteLine();

            Console.WriteLine($"    Buttons as axes (Input.ButtonAxes): " +
                              ButtonAxes.Describe(ButtonAxes.Resolve(config.Input.ButtonAxes, out _), config.Input.ButtonAxisRampMs));

            CheckRequested(config, id);
        }
        catch (DllNotFoundException)
        {
            Console.WriteLine("  vJoyInterface.dll was not found.");
            Console.WriteLine("  Install vJoy (x64) or copy vJoyInterface.dll next to this executable.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Could not query vJoy: {ex.Message}");
        }
    }

    private static void CheckRequested(AppConfig config, uint id)
    {
        var problems = new List<string>();
        foreach (var (name, setting) in new[]
                 {
                     ("steering", config.SteeringAxis),
                     ("throttle", config.ThrottleAxis),
                     ("brake", config.BrakeAxis),
                     ("combined pedals", config.CombinedPedalsAxis),
                 })
        {
            if (!HidUsage.TryParse(setting, out uint usage))
                problems.Add($"'{setting}' (configured for {name}) is not a valid axis name");
            else if (usage != 0 && !VJoy.GetVJDAxisExist(id, usage))
                problems.Add($"the {name} axis {HidUsage.Name(usage)} is not enabled on device {id}");
        }

        var buttonAxes = ButtonAxes.Resolve(config.Input.ButtonAxes, out var axisProblems);
        foreach (var map in buttonAxes)
        {
            if (!VJoy.GetVJDAxisExist(id, map.Usage))
                problems.Add($"Input.ButtonAxes {map}: axis {HidUsage.Name(map.Usage)} is not enabled on device {id} " +
                             $"(vJoyConfig {id} -f -a x y z rx ry -b 16 -p 1 -e all)");
        }
        foreach (string p in axisProblems)
            problems.Add($"Input.ButtonAxes: {p}");

        if (VJoy.GetVJDButtonNumber(id) < 15)
            problems.Add($"device {id} has fewer than 15 buttons; some wheel buttons will not be mapped");
        if (!VJoy.IsDeviceFfb(id))
            problems.Add($"device {id} does not have force feedback enabled, so no game forces will arrive");

        Console.WriteLine();
        if (problems.Count == 0)
        {
            Console.WriteLine("  Configuration looks good.");
            return;
        }

        Console.WriteLine("  Problems to fix in vJoyConf:");
        foreach (string problem in problems)
            Console.WriteLine($"    - {problem}");
    }

    // -----------------------------------------------------------------------

    /// <summary>Prints live wheel input until interrupted.</summary>
    /// <remarks>
    /// The wheel only sends a report when a control changes, so an idle wheel
    /// shows its last known state marked "(no change)", not as missing.
    /// </remarks>
    public static int Monitor(IWheelBackend backend, CancellationToken token, bool verbose = false)
    {
        Console.WriteLine($"Reading from {backend.Name} - {backend.Description}");
        Console.WriteLine("Turn the wheel and press the pedals and buttons. Ctrl+C to stop.");
        if (backend is RawBackend && !verbose)
            Console.WriteLine("(--verbose prints every USB packet as it arrives.)");
        Console.WriteLine();

        var raw = backend as RawBackend;
        if (raw is not null && verbose)
            raw.PacketTap = hex => Console.WriteLine($"\n  {DateTime.Now:HH:mm:ss.fff} IN {hex}");

        uint lastSequence = 0;
        var sinceChange = Stopwatch.StartNew();
        var sinceStallCheck = Stopwatch.StartNew();
        const int blank = 100;

        while (!token.IsCancellationRequested)
        {
            if (raw is not null && sinceStallCheck.ElapsedMilliseconds >= 1000)
            {
                sinceStallCheck.Restart();
                if (raw.TakeInputStallHint() is { } hint)
                    Console.WriteLine($"\r{"",-blank}\r{DateTime.Now:HH:mm:ss.fff} {hint}");
            }

            if (raw is not null && !verbose)
            {
                foreach (string hex in raw.DrainOtherPackets())
                {
                    string note = $"{DateTime.Now:HH:mm:ss.fff} non-input packet (first time seen): {hex}";
                    Console.WriteLine($"\r{note,-blank}");
                }
            }

            string line;
            if (backend.TryRead(out var report))
            {
                if (report.Sequence != lastSequence)
                {
                    lastSequence = report.Sequence;
                    sinceChange.Restart();
                }
                string idle = sinceChange.ElapsedMilliseconds > 250
                    ? $"(no change {sinceChange.Elapsed.TotalSeconds:0}s)"
                    : "";
                string buttons = DescribeButtons(report);
                line = $"steer {report.Steering,7} ({report.SteeringNormalized,6:+0.00;-0.00})  " +
                       $"accel {report.Accelerator,3}  brake {report.Brake,3}  " +
                       $"buttons: {buttons,-24} {idle}";
            }
            else
            {
                line = WheelState.Describe(backend.LinkState);
            }

            Console.Write($"\r{line,-blank}");
            Thread.Sleep(16);
        }

        if (raw is not null)
            raw.PacketTap = null;
        Console.WriteLine();
        return 0;
    }

    /// <summary>
    /// <c>monitor --buttons</c> (raw backend): one line per button change,
    /// taken from every input report as it arrives (not sampled), plus any
    /// non-input packet other than the periodic <c>00 00 00 F0</c> status.
    /// For bisecting which command makes buttons stop reporting: run a
    /// <c>send</c>, then this.
    /// </summary>
    public static int ButtonEvents(IWheelBackend backend, CancellationToken token)
    {
        if (backend is not RawBackend raw)
        {
            Console.Error.WriteLine("monitor --buttons needs the raw backend (--backend Raw).");
            return 1;
        }

        Console.WriteLine($"Button events from {raw.Description}. Ctrl+C to stop.");
        Console.WriteLine("Each line: time, what changed (+pressed / -released), then everything held.");
        Console.WriteLine();

        var clock = Stopwatch.StartNew();
        int last = -1;
        long reports = 0;
        raw.PacketTap = hex =>
        {
            byte[] d = Convert.FromHexString(hex);
            if (d.Length >= 18 && d[1] == 0x01 && d[4] == 0x00)
            {
                reports++;
                int buttons = d[6] | (d[7] << 8);
                if (buttons == last)
                    return;
                string change = last < 0 ? "first report" : ButtonChange(last, buttons);
                last = buttons;
                Out.Line($"{clock.Elapsed.TotalMilliseconds,9:0} ms  {change,-24} held: {ButtonNames(buttons),-28} (0x{buttons:X4}, report {reports})");
            }
            else if (!hex.StartsWith("000000F0", StringComparison.Ordinal))
            {
                Out.Line($"{clock.Elapsed.TotalMilliseconds,9:0} ms  packet {hex}");
            }
        };

        while (!token.IsCancellationRequested)
            Thread.Sleep(50);

        raw.PacketTap = null;
        Out.Flush();
        Console.WriteLine();
        Console.WriteLine($"{reports} input reports.");
        return 0;
    }

    private static readonly (int Bit, string Name)[] ShortButtonNames =
    {
        (0x1000, "A"), (0x2000, "B"), (0x4000, "X"), (0x8000, "Y"),
        (0x0100, "LB"), (0x0200, "RB"), (0x0020, "Back"), (0x0010, "Start"), (0x0400, "Guide"),
        (0x0040, "LS"), (0x0080, "RS"),
        (0x0001, "Up"), (0x0002, "Down"), (0x0004, "Left"), (0x0008, "Right"), (0x0800, "bit0800"),
    };

    internal static string ButtonNames(int buttons)
    {
        var names = ShortButtonNames.Where(b => (buttons & b.Bit) != 0).Select(b => b.Name).ToList();
        return names.Count == 0 ? "-" : string.Join(",", names);
    }

    internal static string ButtonChange(int before, int after)
    {
        var parts = new List<string>();
        foreach (var (bit, name) in ShortButtonNames)
        {
            if ((after & bit) != 0 && (before & bit) == 0) parts.Add("+" + name);
            if ((after & bit) == 0 && (before & bit) != 0) parts.Add("-" + name);
        }
        return string.Join(" ", parts);
    }

    private static string DescribeButtons(in WheelReport report)
    {
        var names = new List<string>();
        foreach (XInputButton button in Enum.GetValues<XInputButton>())
            if (report.IsDown(button))
                names.Add(button.ToString());
        return names.Count == 0 ? "-" : string.Join(",", names);
    }

    /// <summary>Drives the force channels directly, for a fixed time.</summary>
    public static int Force(IWheelBackend backend, byte left, byte right, int durationMs)
    {
        Console.WriteLine($"Sending force channels left={left} right={right} for {durationMs} ms.");
        if (backend is RawBackend raw)
            Console.WriteLine($"Packet template: {raw.ForcePacketDescription}");

        // The wheel only reports changes: take the starting position from the
        // last report (waiting briefly for one), and hold it while it is silent.
        bool known = WheelState.WaitForReport(backend, out var initial, timeoutMs: 500, prompt: false);
        double start = known ? initial.SteeringNormalized : double.NaN;
        uint sequence = initial.Sequence;
        if (!known)
            Console.WriteLine("Starting position unknown: the wheel has not reported yet (tap a pedal first for a measurement).");

        backend.SetForceChannels(left, right);

        var clock = Stopwatch.StartNew();
        double extreme = 0;
        int fresh = 0;
        bool lost = false;
        while (clock.ElapsedMilliseconds < durationMs)
        {
            if (backend.TryRead(out var report))
            {
                if (report.Sequence != sequence)
                {
                    fresh++;
                    sequence = report.Sequence;
                }
                if (!double.IsNaN(start))
                {
                    double delta = report.SteeringNormalized - start;
                    if (Math.Abs(delta) > Math.Abs(extreme)) extreme = delta;
                }
            }
            else if (backend.LinkState == WheelLinkState.Disconnected)
            {
                lost = true;
            }
            Thread.Sleep(5);
        }

        backend.StopForce();
        if (lost)
            Console.WriteLine("The wheel disconnected while the force was applied.");
        if (double.IsNaN(start))
            Console.WriteLine($"Steering movement: not measurable without a starting position ({fresh} reports arrived while applied).");
        else
            Console.WriteLine($"Largest steering movement while applied: {extreme:+0.000;-0.000} of full lock " +
                              $"({fresh} new reports; none means nothing on the wheel moved).");
        return 0;
    }

    /// <summary>
    /// Sweeps one force channel across its range to find out what the values
    /// mean: a magnitude channel rises from zero, a signed channel crosses zero
    /// near the middle.
    /// </summary>
    public static int Characterize(IWheelBackend backend, bool useRightChannel)
    {
        Console.WriteLine();
        Console.WriteLine("Channel characterisation");
        Console.WriteLine("========================");
        Console.WriteLine("Centre the wheel, take your hands off, and make sure the AC adapter is in.");
        Console.Write("Press Enter to start: ");
        Console.ReadLine();

        if (!WheelState.WaitForReport(backend, out var initial, timeoutMs: 30000, prompt: true))
        {
            Console.WriteLine("No report from the wheel. Is it switched on and bound to the receiver?");
            return 1;
        }

        double baseline = initial.SteeringNormalized;
        Console.WriteLine();
        Console.WriteLine("  value   deflection   direction");

        var results = new List<(byte Value, double Deflection)>();
        for (int value = 0; value <= 255; value += 16)
        {
            byte v = (byte)value;
            if (useRightChannel)
                backend.SetForceChannels(0, v);
            else
                backend.SetForceChannels(v, 0);

            double extreme = 0;
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 450)
            {
                if (backend.TryRead(out var report))
                {
                    double delta = report.SteeringNormalized - baseline;
                    if (Math.Abs(delta) > Math.Abs(extreme)) extreme = delta;
                }
                Thread.Sleep(4);
            }

            results.Add((v, extreme));
            string arrow = Math.Abs(extreme) < 0.02 ? "-" : extreme > 0 ? "right" : "left";
            Console.WriteLine($"   0x{v:X2}   {extreme,10:+0.000;-0.000}   {arrow}");

            backend.StopForce();
            Thread.Sleep(250);
        }

        backend.StopForce();
        Console.WriteLine();

        double maxDeflection = results.Max(r => Math.Abs(r.Deflection));
        if (maxDeflection < 0.02)
        {
            Console.WriteLine("Nothing moved. This channel does not drive the motor.");
            return 2;
        }

        bool bothDirections = results.Any(r => r.Deflection > 0.02) && results.Any(r => r.Deflection < -0.02);
        Console.WriteLine(bothDirections
            ? "This channel is signed: low values push one way, high values the other. Set\n" +
              "Ffb.OutputMode to LeftMotorOnly (or RightMotorOnly) and treat 0x80 as centre."
            : "This channel is a magnitude: force grows with the value in one direction only.\n" +
              "You need a second channel for the other direction - try Bidirectional mode.");
        return 0;
    }
}
