using System.Diagnostics;
using System.Text.Json;
using X360WheelBridge.Wheel;

namespace X360WheelBridge.Diagnostics;

/// <summary>One output command to try, and what it did to the wheel.</summary>
public sealed class ForceCandidate
{
    public required string Label { get; init; }

    /// <summary>Raw packet to send, or null to use the two force channels.</summary>
    public byte[]? Packet { get; init; }

    public byte Left { get; init; }
    public byte Right { get; init; }

    /// <summary>
    /// Packet that cancels this candidate: the same command with its payload
    /// zeroed. Sending the configured force packet instead would not
    /// necessarily cancel a command of a different shape.
    /// </summary>
    public byte[]? ReleasePacket { get; init; }

    /// <summary>Template to write to the config if this candidate wins.</summary>
    public string? Template { get; init; }

    /// <summary>Largest steering deflection observed while this was applied.</summary>
    public double Deflection { get; set; }

    /// <summary>Sign of the deflection: which way the wheel was pushed.</summary>
    public double SignedDeflection { get; set; }

    public bool UserFeltIt { get; set; }

    /// <summary>
    /// New input reports received while this was applied. The wheel only
    /// reports changes, so zero means nothing on it moved at all.
    /// </summary>
    public int FreshReports { get; set; }

    /// <summary>The wheel disconnected during this candidate; the result is void.</summary>
    public bool Lost { get; set; }

    /// <summary>False if the run stopped before this candidate was tried.</summary>
    public bool Tried { get; set; }
}

/// <summary>
/// Finds an output command that produces real torque at the wheel's motor.
/// </summary>
/// <remarks>
/// The wheel reports its own steering position, so this can run closed-loop:
/// with the wheel centred and released, apply a candidate command and watch
/// whether the reported position moves. That detects a command which turns the
/// wheel. A command that only adds resistance will not move a released wheel,
/// which is what --interactive is for.
///
/// Nothing here is guesswork about the wheel's firmware beyond the packet
/// shapes the Linux xpad driver documents; unknown command bytes are only sent
/// in --deep mode, which is off by default.
/// </remarks>
public static class MotorDiscovery
{
    private const double HoldMs = 700;
    private const double SettleMs = 500;
    private const double BaselineMs = 900;

    public static int Run(AppConfig config, IWheelBackend backend, bool deep, bool interactive)
    {
        Console.WriteLine();
        Console.WriteLine("Motor discovery");
        Console.WriteLine("===============");
        Console.WriteLine();
        Console.WriteLine("This applies candidate force commands one at a time and watches the wheel's");
        Console.WriteLine("own position report to see whether anything moved.");
        Console.WriteLine();
        Console.WriteLine("Before starting:");
        Console.WriteLine("  1. Plug the wheel's AC adapter in. Without it the force feedback and");
        Console.WriteLine("     active-resistance motors are unpowered and nothing here can work.");
        Console.WriteLine("  2. Centre the wheel and take your hands off it.");
        Console.WriteLine("  3. Make sure the wheel is clamped or resting somewhere it can move freely.");
        Console.WriteLine();

        if (deep)
        {
            Console.WriteLine("  --deep also sends command bytes that are not documented for this device.");
            Console.WriteLine("  That is ordinary interoperability probing, but it is unknown firmware:");
            Console.WriteLine("  there is a small risk of putting the wheel into an odd state. Power");
            Console.WriteLine("  cycling clears anything short of a firmware write, which this never does.");
            Console.WriteLine();
        }

        Console.Write("Press Enter to begin, or Ctrl+C to back out: ");
        Console.ReadLine();

        // The wheel only reports changes, so a hands-off wheel may not have
        // sent anything yet. Get a real position before measuring anything:
        // assuming 0 would make every later reading a fake deflection.
        if (!WheelState.WaitForReport(backend, out _, timeoutMs: 30000, prompt: true))
        {
            Console.WriteLine("No report from the wheel. Is it switched on and bound to the receiver?");
            return 1;
        }

        Console.WriteLine();
        Console.Write("Measuring the resting position... ");
        var (baseline, noise) = MeasureBaseline(backend);
        Console.WriteLine($"centre {baseline:+0.000;-0.000}, noise +/-{noise:0.000}");

        double threshold = Math.Max(noise * 4.0, 0.02);
        Console.WriteLine($"A deflection over {threshold:0.000} counts as movement.");
        Console.WriteLine();

        var candidates = BuildCandidates(backend, deep);

        // Never send anything on the danger list (power-off, input kill, the
        // delayed reset of payload type 03 - which is what dropped the wheel
        // after "command byte 0x04" on the test PC: the reset came ~2 s after 0x03).
        foreach (var unsafeCandidate in candidates.Where(IsDangerous).ToList())
        {
            Console.WriteLine($"Skipping {unsafeCandidate.Label}: " +
                              WheelProtocol.WhyDangerous(unsafeCandidate.Packet ?? unsafeCandidate.ReleasePacket));
            candidates.Remove(unsafeCandidate);
        }
        Console.WriteLine($"Trying {candidates.Count} candidate command(s).");
        Console.WriteLine();

        string? stoppedAt = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            Console.Write($"  {candidate.Label,-46} ");
            Measure(backend, candidate, baseline);
            candidate.Tried = true;

            if (candidate.Lost)
            {
                Console.WriteLine("WHEEL DISCONNECTED during this candidate.");
                // Wait for the wheel's own auto-reconnect, then offer to go on
                // from the next candidate with a fresh resting position.
                if (!WaitForReconnect(backend, out double newBaseline, out double newNoise))
                {
                    stoppedAt = candidate.Label;
                    Console.WriteLine("  It did not come back within 10 s. Stopping; results so far are kept.");
                    break;
                }
                if (i + 1 >= candidates.Count)
                    break;
                Console.Write($"  Continue from the next candidate ({candidates[i + 1].Label})? [Y/n] ");
                if ((Console.ReadLine() ?? "").Trim().StartsWith("n", StringComparison.OrdinalIgnoreCase))
                {
                    stoppedAt = candidate.Label;
                    break;
                }
                baseline = newBaseline;
                noise = newNoise;
                threshold = Math.Max(noise * 4.0, 0.02);
                Console.WriteLine($"  New resting position {baseline:+0.000;-0.000}, threshold {threshold:0.000}.");
                continue;
            }

            Console.Write($"deflection {candidate.Deflection:0.000} ({candidate.FreshReports} reports) ");

            if (candidate.Deflection > threshold)
                Console.Write(candidate.SignedDeflection > 0 ? "-> moved RIGHT" : "-> moved LEFT");

            if (interactive)
            {
                Console.WriteLine();
                Console.Write("      Did you feel resistance or force? [y/N/q] ");
                string answer = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
                if (answer == "q")
                {
                    stoppedAt = candidate.Label;
                    break;
                }
                candidate.UserFeltIt = answer.StartsWith("y");
            }
            else
            {
                Console.WriteLine();
            }
        }

        var lostOn = candidates.Where(c => c.Lost).Select(c => c.Label).ToList();
        if (lostOn.Count > 0)
            Console.WriteLine($"\nThe wheel disconnected during: {string.Join("; ", lostOn)}");
        int untried = candidates.Count(c => !c.Tried);
        if (untried > 0)
            Console.WriteLine($"Stopped after '{stoppedAt}'; {untried} candidate(s) were not tried.");

        backend.StopForce();
        WriteLog(backend, candidates, baseline, noise, threshold, deep, interactive);
        return Report(config, candidates, threshold);
    }

    // -----------------------------------------------------------------------

    /// <summary>
    /// After a disconnect: waits up to 10 s for the wheel to reconnect, then
    /// for a fresh report (the position may have changed, so the old one is
    /// not reused), and re-measures the resting position.
    /// </summary>
    private static bool WaitForReconnect(IWheelBackend backend, out double baseline, out double noise)
    {
        baseline = 0;
        noise = 0.002;
        backend.StopForce();
        Console.WriteLine("  Waiting up to 10 s for it to reconnect...");
        var clock = Stopwatch.StartNew();
        while (backend.LinkState == WheelLinkState.Disconnected && clock.ElapsedMilliseconds < 10_000)
            Thread.Sleep(50);
        if (backend.LinkState == WheelLinkState.Disconnected)
            return false;

        Console.WriteLine("  Reconnected. Re-centre the wheel and take your hands off it.");
        if (!WheelState.WaitForReport(backend, out _, timeoutMs: 30_000, prompt: true))
            return false;
        (baseline, noise) = MeasureBaseline(backend);
        return true;
    }

    private static (double Centre, double Noise) MeasureBaseline(IWheelBackend backend)
    {
        // Seeded from the last report (Run waited for one), and held while the
        // wheel is silent, so an idle wheel gives its true resting position.
        var (samples, _, _) = Sample(backend, BaselineMs);
        if (samples.Count == 0)
        {
            backend.TryRead(out var last);
            return (last.SteeringNormalized, 0.002);
        }

        double mean = samples.Average();
        double noise = samples.Max(v => Math.Abs(v - mean));
        return (mean, Math.Max(noise, 0.002));
    }

    private static void Measure(IWheelBackend backend, ForceCandidate candidate, double baseline)
    {
        Apply(backend, candidate);

        var (samples, fresh, lost) = Sample(backend, HoldMs);

        Release(backend, candidate);
        var settle = Sample(backend, SettleMs);

        candidate.FreshReports = fresh;
        candidate.Lost = lost || settle.Lost;
        if (candidate.Lost || samples.Count == 0)
            return;

        double signed = 0;
        foreach (double sample in samples)
        {
            double delta = sample - baseline;
            if (Math.Abs(delta) > Math.Abs(signed))
                signed = delta;
        }

        candidate.SignedDeflection = signed;
        candidate.Deflection = Math.Abs(signed);
    }

    private static bool IsDangerous(ForceCandidate c) =>
        (c.Packet is not null && WheelProtocol.WhyDangerous(c.Packet) is not null) ||
        (c.ReleasePacket is not null && WheelProtocol.WhyDangerous(c.ReleasePacket) is not null);

    private static void Apply(IWheelBackend backend, ForceCandidate candidate)
    {
        if (candidate.Packet is not null)
            backend.SendRawPacket(candidate.Packet);
        else
            backend.SetForceChannels(candidate.Left, candidate.Right);
    }

    private static void Release(IWheelBackend backend, ForceCandidate candidate)
    {
        if (candidate.ReleasePacket is not null)
            backend.SendRawPacket(candidate.ReleasePacket);
        backend.StopForce();
    }

    /// <summary>
    /// Samples the wheel's position for a while. Between reports the last
    /// reported position is held: the wheel only reports changes, so silence
    /// means it has not moved. Lost is set if the wheel disconnected.
    /// </summary>
    private static (List<double> Samples, int Fresh, bool Lost) Sample(IWheelBackend backend, double durationMs)
    {
        var samples = new List<double>();
        int fresh = 0;
        bool lost = false;
        uint? sequence = backend.TryRead(out var first) ? first.Sequence : null;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalMilliseconds < durationMs)
        {
            if (backend.TryRead(out var report))
            {
                samples.Add(report.SteeringNormalized);
                if (report.Sequence != sequence)
                {
                    if (sequence is not null) fresh++;
                    sequence = report.Sequence;
                }
            }
            else if (backend.LinkState == WheelLinkState.Disconnected)
            {
                lost = true;
            }
            Thread.Sleep(4);
        }
        return (samples, fresh, lost);
    }

    // -----------------------------------------------------------------------

    private static List<ForceCandidate> BuildCandidates(IWheelBackend backend, bool deep)
    {
        var list = new List<ForceCandidate>
        {
            // The two vibration channels, which is all XInput can reach.
            new() { Label = "vibration: left=255 right=0", Left = 255, Right = 0 },
            new() { Label = "vibration: left=0 right=255", Left = 0, Right = 255 },
            new() { Label = "vibration: left=255 right=255", Left = 255, Right = 255 },
            new() { Label = "vibration: left=128 right=0", Left = 128, Right = 0 },
            new() { Label = "vibration: left=0 right=128", Left = 0, Right = 128 },
        };

        if (!backend.SupportsRawOutput)
            return list;

        // The wireless rumble packet carries four bytes the wired protocol does
        // not use. If the wheel takes a torque command anywhere, an unused byte
        // of the packet it already receives is the first place to look.
        foreach (int index in new[] { 4, 7, 8, 9, 10, 11 })
        {
            foreach (byte value in new byte[] { 0xFF, 0x80 })
            {
                var packet = new byte[] { 0x00, 0x01, 0x0F, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
                packet[index] = value;
                list.Add(new ForceCandidate
                {
                    Label = $"rumble packet: byte[{index}]=0x{value:X2}",
                    Packet = packet,
                    ReleasePacket = new byte[] { 0x00, 0x01, 0x0F, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
                    Template = TemplateWithChannel(packet, index),
                });
            }
        }

        if (!deep)
            return list;

        // Unknown command bytes, with both force channels driven so a command
        // that is a superset of rumble still shows up.
        for (byte cmd = 0x02; cmd <= 0x0F; cmd++)
        {
            var packet = new byte[] { 0x00, cmd, 0x0F, 0xC0, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00 };
            list.Add(new ForceCandidate
            {
                Label = $"command byte 0x{cmd:X2}, channels 255/255",
                Packet = packet,
                ReleasePacket = new byte[] { 0x00, cmd, 0x0F, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
                Template = $"00 {cmd:X2} 0F C0 00 {{L}} {{R}} 00 00 00 00 00",
            });
        }

        // Header variants on the known rumble command. 0x00 0x00 0x08 is the
        // LED and power-off family, so it is left alone: 0x00 0x00 0x08 0xC0
        // switches the wheel off.
        foreach (byte header in new byte[] { 0x09, 0x0B, 0x0D, 0x10 })
        {
            var packet = new byte[] { 0x00, 0x01, header, 0xC0, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00 };
            list.Add(new ForceCandidate
            {
                Label = $"rumble header byte[2]=0x{header:X2}, channels 255/255",
                Packet = packet,
                ReleasePacket = new byte[] { 0x00, 0x01, header, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
                Template = $"00 01 {header:X2} C0 00 {{L}} {{R}} 00 00 00 00 00",
            });
        }

        return list;
    }

    private static string TemplateWithChannel(byte[] packet, int channelIndex)
    {
        var parts = packet.Select((b, i) => i == channelIndex ? "{L}" : $"{b:X2}");
        return string.Join(' ', parts);
    }

    // -----------------------------------------------------------------------

    /// <summary>
    /// Dumps the full run to a JSON file. Every candidate is recorded, not just
    /// the ones that moved: a run where nothing moved is itself the result, and
    /// the numbers are what make it possible to compare two runs.
    /// </summary>
    private static void WriteLog(IWheelBackend backend, List<ForceCandidate> candidates,
        double baseline, double noise, double threshold, bool deep, bool interactive)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "discover-results.json");
        try
        {
            var log = new
            {
                Backend = backend.Name,
                backend.Description,
                Deep = deep,
                Interactive = interactive,
                RestingPosition = baseline,
                NoiseFloor = noise,
                MovementThreshold = threshold,
                Candidates = candidates.Select(c => new
                {
                    c.Label,
                    Packet = c.Packet is null ? null : Convert.ToHexString(c.Packet),
                    c.Left,
                    c.Right,
                    c.Template,
                    c.Deflection,
                    c.SignedDeflection,
                    c.UserFeltIt,
                    c.FreshReports,
                    c.Lost,
                    c.Tried,
                }),
            };

            File.WriteAllText(path, JsonSerializer.Serialize(log, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine();
            Console.WriteLine($"Full results written to {path}");
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine($"(could not write the results file: {ex.Message})");
        }
    }

    private static int Report(AppConfig config, List<ForceCandidate> candidates, double threshold)
    {
        Console.WriteLine();
        Console.WriteLine("Results");
        Console.WriteLine("-------");

        var ranked = candidates
            .Where(c => c.Tried && !c.Lost)
            .OrderByDescending(c => c.UserFeltIt)
            .ThenByDescending(c => c.Deflection)
            .ToList();

        foreach (var candidate in ranked.Take(10))
        {
            string felt = candidate.UserFeltIt ? " (you felt it)" : "";
            Console.WriteLine($"  {candidate.Deflection:0.000}  {candidate.Label}{felt}");
        }

        var winner = ranked.FirstOrDefault(c => c.UserFeltIt || c.Deflection > threshold);
        Console.WriteLine();

        if (winner is null)
        {
            Console.WriteLine("No candidate moved the wheel.");
            Console.WriteLine();
            Console.WriteLine("What that means, and what to try next:");
            Console.WriteLine("  * Check the AC adapter first. On battery power the motors are dead and");
            Console.WriteLine("    every result here will be a zero.");
            Console.WriteLine("  * Re-run with --interactive: a command that adds resistance rather than");
            Console.WriteLine("    turning the wheel will not move a released wheel, so only your hands");
            Console.WriteLine("    can detect it.");
            Console.WriteLine("  * On the XInput backend, only the two vibration channels can be reached.");
            Console.WriteLine("    Set up raw mode (see README) to probe actual packets.");
            Console.WriteLine("  * In raw mode, re-run with --deep to try undocumented command bytes.");
            return 2;
        }

        Console.WriteLine($"Best result: {winner.Label}");
        if (winner.Deflection > threshold)
        {
            Console.WriteLine($"  The wheel moved {(winner.SignedDeflection > 0 ? "right" : "left")} " +
                              $"by {winner.Deflection:0.000} of full lock.");
        }

        if (winner.Template is null)
        {
            Console.WriteLine();
            Console.WriteLine("This is one of the standard vibration channels, so no config change is");
            Console.WriteLine("needed. Set Ffb.OutputMode to match what you saw:");
            Console.WriteLine("  * if left and right pushed the wheel opposite ways   -> Bidirectional");
            Console.WriteLine("  * if only one channel did anything                   -> LeftMotorOnly / RightMotorOnly");
            Console.WriteLine("  * if both did the same thing                         -> BothMotors");
            return 0;
        }

        Console.WriteLine();
        Console.WriteLine($"Suggested force packet template:  {winner.Template}");
        Console.Write("Write it to the config file? [y/N] ");
        if ((Console.ReadLine() ?? "").Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase))
        {
            config.Ffb.RawForcePacket = winner.Template;
            config.Backend = WheelBackendKind.Raw;
            string path = string.IsNullOrEmpty(config.FilePath) ? AppConfig.DefaultPath : config.FilePath;
            config.Save(path);
            Console.WriteLine($"Saved to {path}.");
            Console.WriteLine("Next: run 'WheelBridge characterize' to work out what values that byte takes.");
        }

        return 0;
    }
}
