namespace X360WheelBridge.Wheel;

/// <summary>
/// Best-effort detection of a wheel that is connected but has stopped sending
/// input reports, a state seen on hardware that only a wheel power cycle
/// clears (docs/PROTOCOL.md, "Connected but silent"). Deliberately
/// conservative: it only ever produces a hint, once per occurrence.
/// </summary>
/// <remarks>
/// Two triggers, both requiring the link to be alive (non-input packets still
/// arriving, and no "pad gone" presence packet):
/// <list type="bullet">
/// <item>No input report at all for <see cref="NoReportAfterConnectMs"/> after
/// start or (re)connect. The wheel only reports changes, so an untouched wheel
/// can look like this too; the hint says so.</item>
/// <item>No input report for <see cref="QuietInputMs"/> while <c>00 F8</c>
/// packets come faster than their normal ~2 s rhythm (at least
/// <see cref="ExtraF8Threshold"/> gaps under <see cref="ShortF8GapMs"/> in the
/// last <see cref="F8WindowMs"/>). In the stuck state each press produced an
/// F8 instead of a report. F8 alone proves nothing: it alternates 01/02 every
/// ~2 s on a healthy link.</item>
/// </list>
/// Thread-safe: packets are fed from the USB reader thread, hints taken from
/// the UI loop.
/// </remarks>
public sealed class InputStallDetector
{
    public const double NoReportAfterConnectMs = 60_000;
    public const double QuietInputMs = 10_000;
    public const double F8WindowMs = 10_000;
    public const double ShortF8GapMs = 1_000;
    public const int ExtraF8Threshold = 3;
    public const double LinkFreshMs = 5_000;

    public const string Hint =
        "The wheel is connected but not sending input. Hold the Guide button ~10 s to switch it off, " +
        "then press it to turn it back on.";

    private readonly object _gate = new();
    private readonly Queue<double> _shortF8Gaps = new();
    private double _sinceMs;                       // start or last (re)connect
    private double? _lastInputMs;
    private double _lastStatusMs = double.NegativeInfinity;
    private double _lastF8Ms = double.NegativeInfinity;
    private bool _absent;
    private bool _presenceSeen;   // the receiver has said "pad present" since start / reconnect
    private bool _warned;

    public InputStallDetector(double nowMs) => _sinceMs = nowMs;

    /// <summary>Any packet that is not an input report: the link is alive.</summary>
    public void OnStatusPacket(double nowMs)
    {
        lock (_gate)
            _lastStatusMs = nowMs;
    }

    /// <summary>A <c>00 F8 ..</c> packet (also counts as status).</summary>
    public void OnF8(double nowMs)
    {
        lock (_gate)
        {
            _lastStatusMs = nowMs;
            if (nowMs - _lastF8Ms < ShortF8GapMs)
                _shortF8Gaps.Enqueue(nowMs);
            _lastF8Ms = nowMs;
        }
    }

    public void OnInputReport(double nowMs)
    {
        lock (_gate)
        {
            _lastInputMs = nowMs;
            _absent = false;
            _warned = false;   // recovered: a later stall is a new occurrence
            _shortF8Gaps.Clear();
        }
    }

    /// <summary>The receiver reports the pad present after it was absent.</summary>
    public void OnConnect(double nowMs)
    {
        lock (_gate)
        {
            _presenceSeen = true;
            if (!_absent)
                return;
            _absent = false;
            _sinceMs = nowMs;
            _lastInputMs = null;
            _warned = false;
            _shortF8Gaps.Clear();
        }
    }

    /// <summary>The receiver reports the pad gone. Nothing to warn about while it is off.</summary>
    public void OnDisconnect(double nowMs)
    {
        lock (_gate)
        {
            _absent = true;
            _presenceSeen = false;
            _warned = false;
            _shortF8Gaps.Clear();
        }
    }

    /// <summary>The hint was given another way: do not repeat it for this occurrence.</summary>
    public void MarkWarned()
    {
        lock (_gate)
            _warned = true;
    }

    /// <summary>
    /// Returns the hint the first time a stall is detected, then null until
    /// the wheel recovers (or reconnects) and stalls again.
    /// </summary>
    public string? TakeHint(double nowMs)
    {
        lock (_gate)
        {
            while (_shortF8Gaps.Count > 0 && nowMs - _shortF8Gaps.Peek() > F8WindowMs)
                _shortF8Gaps.Dequeue();

            if (_warned || _absent)
                return null;

            // A silent wheel may send nothing at all, not even 00 F8 status
            // (a bridge restart on hardware: no hint after 60 s because the
            // link never looked "fresh"). The receiver saying "present" is
            // proof enough of a live link for the no-report trigger; the F8
            // burst trigger still needs the packets themselves.
            bool fresh = nowMs - _lastStatusMs <= LinkFreshMs;
            bool neverReported = _lastInputMs is null && nowMs - _sinceMs >= NoReportAfterConnectMs
                                 && (fresh || _presenceSeen);
            bool quiet = (_lastInputMs is null ? nowMs - _sinceMs : nowMs - _lastInputMs.Value) >= QuietInputMs;
            bool f8Burst = fresh && quiet && _shortF8Gaps.Count >= ExtraF8Threshold;

            if (!neverReported && !f8Burst)
                return null;

            _warned = true;
            return f8Burst
                ? Hint + " (No input reports, but the receiver keeps sending 00 F8 status packets - " +
                  "the pattern seen when the wheel is stuck.)"
                : Hint + " (No input report in " + Math.Round((nowMs - _sinceMs) / 1000) + " s. " +
                  "If you simply haven't touched the wheel or pedals yet, ignore this: it only reports changes.)";
        }
    }
}
