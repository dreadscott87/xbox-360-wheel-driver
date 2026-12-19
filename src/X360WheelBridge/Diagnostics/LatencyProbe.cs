using System.Diagnostics;
using System.Globalization;

namespace X360WheelBridge.Diagnostics;

/// <summary>
/// A bounded bag of latency samples (ms), summarised and emptied once a
/// second. Any thread; the lock is held for an array write.
/// </summary>
public sealed class LatencyStats
{
    private readonly double[] _samples;
    private int _count;
    private long _dropped;
    private readonly object _gate = new();

    public LatencyStats(int capacity = 2048) => _samples = new double[capacity];

    public void Add(double ms)
    {
        if (double.IsNaN(ms) || ms < 0)
            return;
        lock (_gate)
        {
            if (_count < _samples.Length) _samples[_count++] = ms;
            else _dropped++;
        }
    }

    /// <summary>Count, median and 95th percentile of the samples since the last call, then empties.</summary>
    public (int Count, double Median, double P95) TakeSummary()
    {
        double[] copy;
        lock (_gate)
        {
            copy = _samples.AsSpan(0, _count).ToArray();
            _count = 0;
        }
        if (copy.Length == 0)
            return (0, double.NaN, double.NaN);
        Array.Sort(copy);
        return (copy.Length, Percentile(copy, 0.5), Percentile(copy, 0.95));
    }

    internal static double Percentile(double[] sorted, double q)
    {
        double pos = q * (sorted.Length - 1);
        int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }
}

/// <summary>
/// Running cross-correlation of the change in steering against the change
/// in the game's force, at a fixed sample interval, over the last N samples
/// (10 s at 100 Hz). The lag with the strongest correlation, either sign
/// (a centring force is anti-correlated with the motion), is the loop's
/// delay as the bridge sees it: steering seen by the bridge -> vJoy ->
/// game -> vJoy FFB -> the bridge's force tick. The radio both ways is not
/// in it.
/// </summary>
public sealed class LagEstimator
{
    private readonly double[] _x, _y;
    private int _head, _count;

    public LagEstimator(int samples = 1000)
    {
        _x = new double[samples];
        _y = new double[samples];
    }

    public int Count => _count;

    /// <summary>One sample: x = steering change, y = force change, over the same tick.</summary>
    public void Add(double x, double y)
    {
        _x[_head] = x;
        _y[_head] = y;
        _head = (_head + 1) % _x.Length;
        if (_count < _x.Length) _count++;
    }

    /// <summary>
    /// Best lag in samples (0..maxLag) and its normalised correlation
    /// (-1..1). x leads: y[t] is compared with x[t - lag].
    /// </summary>
    public (int Lag, double Correlation) Estimate(int maxLag)
    {
        int n = _count;
        if (n < maxLag + 20)
            return (-1, 0);
        int start = (_head - n + _x.Length) % _x.Length;
        double At(double[] a, int i) => a[(start + i) % a.Length];

        int bestLag = -1;
        double best = 0, bestSigned = 0;
        for (int lag = 0; lag <= maxLag; lag++)
        {
            double sxy = 0, sxx = 0, syy = 0;
            for (int i = lag; i < n; i++)
            {
                double xv = At(_x, i - lag), yv = At(_y, i);
                sxy += xv * yv;
                sxx += xv * xv;
                syy += yv * yv;
            }
            if (sxx <= 0 || syy <= 0)
                continue;
            double r = sxy / Math.Sqrt(sxx * syy);
            if (Math.Abs(r) > best)
            {
                best = Math.Abs(r);
                bestSigned = r;
                bestLag = lag;
            }
        }
        return (bestLag, bestSigned);
    }
}

/// <summary>
/// `run --latency`: where the loop's time goes. Each stage is a
/// <see cref="LatencyStats"/>; <see cref="SummaryLine"/> prints them once a
/// second. Off unless asked for; when on, the cost is a timestamp and a
/// locked array write per event, plus one 21-lag correlation of 1000
/// samples a second.
/// </summary>
public sealed class LatencyProbe
{
    /// <summary>One clock for every thread: Stopwatch ticks in ms.</summary>
    public static double NowMs => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    /// <summary>1. Wheel report received (USB reader) -> vJoy steering axis written (run loop).</summary>
    public readonly LatencyStats InputPath = new();

    /// <summary>2. vJoy FFB callback with a constant update -> its 08 01 OUT packet written.</summary>
    public readonly LatencyStats OutputPath = new();

    /// <summary>3. Effect-channel OUT packet -> its ACK (00 00 00 9S / AS), first in first out.</summary>
    public readonly LatencyStats AckRoundTrip = new();

    /// <summary>4. Interval between input reports while the wheel is reporting (gaps over 200 ms left out).</summary>
    public readonly LatencyStats InInterval = new();

    /// <summary>5. How long WinUsb_WritePipe blocks per OUT packet (on the writer thread, in run).</summary>
    public readonly LatencyStats WriteBlock = new();

    /// <summary>Loop estimate: steering change vs force change at the FFB tick.</summary>
    public readonly LagEstimator Loop = new(1000);

    private readonly System.Collections.Concurrent.ConcurrentQueue<double> _awaitingAck = new();
    private long _acksUnmatched;
    private bool _fifoUsed;

    /// <summary>An ACK-bearing effect packet went out (any thread).</summary>
    public void OnAckablePacketSent(double sentMs)
    {
        _fifoUsed = true;
        _awaitingAck.Enqueue(sentMs);
        // Packets the wheel never answers would grow the queue: drop the
        // oldest beyond 64, and anything older than half a second.
        while (_awaitingAck.Count > 64 && _awaitingAck.TryDequeue(out _)) _acksUnmatched++;
    }

    /// <summary>An ACK came in (USB reader thread).</summary>
    public void OnAck(double nowMs)
    {
        while (_awaitingAck.TryPeek(out double sent) && nowMs - sent > 500)
        {
            _awaitingAck.TryDequeue(out _);
            _acksUnmatched++;
        }
        if (_awaitingAck.TryDequeue(out double sentMs))
            AckRoundTrip.Add(nowMs - sentMs);
    }

    /// <summary>OUT packets sent but not yet acknowledged.</summary>
    public int AwaitingAck => _awaitingAck.Count;

    /// <summary>
    /// The once-a-second line. <paramref name="loopSampleMs"/> is the FFB
    /// tick interval the loop samples were taken at.
    /// </summary>
    public string SummaryLine(double loopSampleMs)
    {
        string S(string name, LatencyStats s)
        {
            var (n, med, p95) = s.TakeSummary();
            return n == 0
                ? $"{name} -"
                : string.Create(CultureInfo.InvariantCulture, $"{name} {med:0.0}/{p95:0.0}");
        }
        var (lag, r) = Loop.Estimate((int)Math.Ceiling(200 / loopSampleMs));
        string loop = lag < 0
            ? "loop - (need 10 s of steering)"
            : string.Create(CultureInfo.InvariantCulture, $"loop {lag * loopSampleMs:0} ms (r {r:+0.00;-0.00})");
        return "latency ms med/p95: " +
               S("in->vjoy", InputPath) + " | " +
               S("ffb->out", OutputPath) + " | " +
               S("out->ack", AckRoundTrip) + (_fifoUsed ? $" (awaiting {AwaitingAck}, lost {_acksUnmatched})" : "") + " | " +
               S("in-interval", InInterval) + " | " +
               S("write", WriteBlock) + " (writer thread) | " +
               loop;
    }
}
