using System.Diagnostics;
using X360WheelBridge.Wheel;

namespace X360WheelBridge.Diagnostics;

/// <summary>
/// Helpers for measuring the wheel's position when it only reports changes.
/// </summary>
/// <remarks>
/// Over the wireless receiver the wheel sends an input report only when a
/// control changes. A hands-off wheel is therefore silent, and the last report
/// is its current position. Measurements hold that value; they never treat
/// silence as zero.
/// </remarks>
internal static class WheelState
{
    /// <summary>
    /// Returns the wheel's current state, waiting for a first report if none
    /// has arrived since the backend was opened. When <paramref name="prompt"/>
    /// is set, asks the user to tap a pedal: that makes the wheel send a full
    /// report (steering included) without moving the steering.
    /// </summary>
    public static bool WaitForReport(IWheelBackend backend, out WheelReport report, int timeoutMs, bool prompt)
    {
        // A presence answer and any queued report usually land within a few
        // milliseconds of opening.
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 300)
        {
            if (backend.TryRead(out report))
                return true;
            Thread.Sleep(10);
        }

        if (prompt)
        {
            Console.WriteLine(backend.LinkState switch
            {
                WheelLinkState.Disconnected =>
                    "The receiver says no wheel is connected. Switch the wheel on / bind it, then tap a pedal.",
                WheelLinkState.AwaitingReport =>
                    "The wheel is connected but idle, so its position is not known yet.",
                _ => "No report from the wheel yet.",
            });
            Console.WriteLine("Tap the brake pedal once (do not turn the wheel) so it sends its state...");
        }

        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (backend.TryRead(out report))
            {
                if (prompt)
                {
                    // Let the pedal come back up so later reports are not pedal noise.
                    WaitForQuiet(backend, 400, 3000);
                    backend.TryRead(out report);
                    Console.WriteLine("Got it.");
                }
                return true;
            }
            Thread.Sleep(10);
        }

        report = default;
        return false;
    }

    /// <summary>Waits until no new report has arrived for <paramref name="quietMs"/>.</summary>
    public static void WaitForQuiet(IWheelBackend backend, int quietMs, int timeoutMs)
    {
        backend.TryRead(out var last);
        uint sequence = last.Sequence;
        var sinceChange = Stopwatch.StartNew();
        var total = Stopwatch.StartNew();
        while (total.ElapsedMilliseconds < timeoutMs && sinceChange.ElapsedMilliseconds < quietMs)
        {
            if (backend.TryRead(out var r) && r.Sequence != sequence)
            {
                sequence = r.Sequence;
                sinceChange.Restart();
            }
            Thread.Sleep(5);
        }
    }

    public static string Describe(WheelLinkState state) => state switch
    {
        WheelLinkState.Disconnected => "wheel not connected (the receiver reports the pad absent)",
        WheelLinkState.AwaitingReport => "wheel connected, no report yet - move any control",
        WheelLinkState.Unknown => "no report from the wheel yet - move any control",
        _ => "wheel reporting",
    };
}
