using System.Diagnostics;
using X360WheelBridge.Native;
using X360WheelBridge.Wheel;

namespace X360WheelBridge.Diagnostics;

public static class Commands
{
    /// <summary>Reports on everything the bridge depends on.</summary>
    public static int Info(AppConfig config, string configPath)
    {
        Console.WriteLine();
        Console.WriteLine("Xbox 360 Wireless Racing Wheel bridge - system check");
        Console.WriteLine("===================================================");
        Console.WriteLine();
        Console.WriteLine($"Config file: {configPath}{(File.Exists(configPath) ? "" : "  (not present, using defaults)")}");
        Console.WriteLine($"Backend setting: {config.Backend}");
        Console.WriteLine();

        ReportXInput();
        Console.WriteLine();
        ReportReceivers();
        Console.WriteLine();
        ReportVJoy(config);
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
    public static int Monitor(IWheelBackend backend, CancellationToken token)
    {
        Console.WriteLine($"Reading from {backend.Name} - {backend.Description}");
        Console.WriteLine("Turn the wheel and press the pedals and buttons. Ctrl+C to stop.");
        Console.WriteLine();

        while (!token.IsCancellationRequested)
        {
            if (backend.TryRead(out var report))
            {
                string buttons = DescribeButtons(report);
                Console.Write($"\rsteer {report.Steering,7} ({report.SteeringNormalized,6:+0.00;-0.00})  " +
                              $"accel {report.Accelerator,3}  brake {report.Brake,3}  " +
                              $"buttons: {buttons,-40}");
            }
            else
            {
                Console.Write("\rwheel not reporting                                                        ");
            }
            Thread.Sleep(16);
        }

        Console.WriteLine();
        return 0;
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

        backend.SetForceChannels(left, right);

        var clock = Stopwatch.StartNew();
        double start = double.NaN, extreme = 0;
        while (clock.ElapsedMilliseconds < durationMs)
        {
            if (backend.TryRead(out var report))
            {
                if (double.IsNaN(start)) start = report.SteeringNormalized;
                double delta = report.SteeringNormalized - start;
                if (Math.Abs(delta) > Math.Abs(extreme)) extreme = delta;
            }
            Thread.Sleep(5);
        }

        backend.StopForce();
        Console.WriteLine($"Largest steering movement while applied: {extreme:+0.000;-0.000} of full lock.");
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

        if (!backend.TryRead(out var initial))
        {
            Console.WriteLine("The wheel is not reporting.");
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
