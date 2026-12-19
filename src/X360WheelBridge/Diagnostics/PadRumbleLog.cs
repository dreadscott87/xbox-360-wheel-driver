using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace X360WheelBridge.Diagnostics;

/// <summary>
/// run --pad-rumble-log: one CSV line per ViGEm feedback notification on the
/// virtual Xbox 360 controller, with the steering and pedals at that moment.
/// Every notification is written, repeats included. Written from the ViGEm
/// callback thread, never the run loop (the file write takes a lock only
/// against the other writer and Dispose).
/// </summary>
/// <remarks>
/// Why: a 360 title in Xenia (hid = sdl, controller_subtypes = 0:wheel)
/// sends its only FFB call, XamInputSetState, as two 16-bit motor values;
/// SDL passes them on as SDL_RumbleGamepad to our virtual pad, where ViGEm
/// delivers them as large/small motor bytes. The log lets us see what the
/// game asked of the wheel against what the wheel was doing.
/// </remarks>
public sealed class PadRumbleLog : IDisposable
{
    public const string Header =
        "# t_ms = ms since the log opened (Stopwatch); large/small = ViGEm motor bytes 0-255 " +
        "(XInput's 16-bit value >> 8); led = ViGEm LED number; user = XInput slot (-1 unknown); " +
        "steer = rim -1..+1 (+ right, raw: no lead, no curve); accel/brake = 0-255; pad_lx = left stick X sent; buttons = hex";
    public const string Columns = "t_ms,large,small,led,user,steer,accel,brake,pad_lx,buttons";

    private readonly StreamWriter _writer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private bool _disposed;

    public PadRumbleLog(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        _writer = new StreamWriter(new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false))
        {
            AutoFlush = false,
        };
        _writer.WriteLine(Header);
        _writer.WriteLine(Columns);
        _writer.Flush();
    }

    public string Path { get; }
    public long Lines { get; private set; }

    /// <summary>The input at this moment, set by the run loop (any thread may read it).</summary>
    public volatile InputSnapshot? Input;

    public sealed record InputSnapshot(double Steer, byte Accel, byte Brake, short PadLeftX, ushort Buttons);

    public void OnFeedback(byte large, byte small, byte led, int userIndex)
    {
        double t = _clock.Elapsed.TotalMilliseconds;
        var input = Input;
        string line = Format(t, large, small, led, userIndex, input);
        lock (_gate)
        {
            if (_disposed)
                return;
            _writer.WriteLine(line);
            Lines++;
            if (Lines % 50 == 0)
                _writer.Flush();
        }
    }

    internal static string Format(double t, byte large, byte small, byte led, int userIndex, InputSnapshot? input)
    {
        var c = CultureInfo.InvariantCulture;
        return input is null
            ? string.Format(c, "{0:0.000},{1},{2},{3},{4},,,,,", t, large, small, led, userIndex)
            : string.Format(c, "{0:0.000},{1},{2},{3},{4},{5:0.0000},{6},{7},{8},{9:X4}",
                t, large, small, led, userIndex, input.Steer, input.Accel, input.Brake, input.PadLeftX, input.Buttons);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _writer.Flush(); _writer.Dispose(); } catch { }
        }
    }
}

/// <summary>WheelBridge rumblelog-summary: what a --pad-rumble-log capture says. Pure.</summary>
public static class RumbleLogSummary
{
    public static string Summarise(IEnumerable<string> lines)
    {
        var c = CultureInfo.InvariantCulture;
        var t = new List<double>();
        var large = new List<int>();
        var small = new List<int>();
        var diff = new List<double>();
        var steer = new List<double>();
        int bad = 0;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("t_ms"))
                continue;
            string[] f = line.Split(',');
            if (f.Length < 3 || !double.TryParse(f[0], NumberStyles.Float, c, out double tm)
                || !int.TryParse(f[1], out int l) || !int.TryParse(f[2], out int s))
            {
                bad++;
                continue;
            }
            t.Add(tm); large.Add(l); small.Add(s);
            if (f.Length > 5 && double.TryParse(f[5], NumberStyles.Float, c, out double st))
            {
                diff.Add(l - s);
                steer.Add(st);
            }
        }

        var sb = new StringBuilder();
        if (t.Count == 0)
            return $"No notifications in the file{(bad > 0 ? $" ({bad} unreadable lines)" : "")}.";
        double span = t[^1] - t[0];
        sb.AppendLine($"Notifications: {t.Count} over {span / 1000.0:0.0} s" +
                      (span > 0 ? $", {(t.Count - 1) / (span / 1000.0):0.0} per second" : "") +
                      (bad > 0 ? $" ({bad} unreadable lines skipped)" : ""));
        if (t.Count > 1)
        {
            var gaps = t.Zip(t.Skip(1), (a, b) => b - a).OrderBy(g => g).ToList();
            sb.AppendLine($"Interval ms: min {gaps[0]:0.0}, median {gaps[gaps.Count / 2]:0.0}, max {gaps[^1]:0.0}");
        }
        int changes = 0;
        for (int i = 1; i < t.Count; i++)
            if (large[i] != large[i - 1] || small[i] != small[i - 1]) changes++;
        sb.AppendLine($"Value changes: {changes} ({(t.Count > 1 ? 100.0 * changes / (t.Count - 1) : 0):0}% of notifications; the rest repeat)");
        sb.AppendLine($"Large motor: {large.Min()}..{large.Max()}, mean {large.Average():0.0}, non-zero {Pct(large.Count(v => v != 0), t.Count)}");
        sb.AppendLine($"Small motor: {small.Min()}..{small.Max()}, mean {small.Average():0.0}, non-zero {Pct(small.Count(v => v != 0), t.Count)}");
        int both = large.Zip(small).Count(p => p.First != 0 && p.Second != 0);
        sb.AppendLine(both > 0
            ? $"Both motors non-zero at once: yes, {Pct(both, t.Count)}"
            : "Both motors non-zero at once: never (one side at a time, consistent with a signed force split in two)");
        if (diff.Count >= 3)
        {
            double r = Correlation(diff, steer);
            sb.AppendLine(double.IsNaN(r)
                ? "Correlation of (large - small) with steering: n/a (one of them is constant)"
                : $"Correlation of (large - small) with steering: {r:+0.00;-0.00} over {diff.Count} samples " +
                  (Math.Abs(r) >= 0.5 ? (r < 0 ? "(large grows when steering left: centring-like)" : "(large grows when steering right)") : "(weak)"));
        }
        else
        {
            sb.AppendLine("Correlation with steering: n/a (no steering column)");
        }
        sb.AppendLine($"Quantisation: {Quantisation(large.Concat(small).Where(v => v != 0).ToList())}");
        return sb.ToString().TrimEnd();
    }

    private static string Pct(int n, int total) => $"{n} ({100.0 * n / Math.Max(total, 1):0}%)";

    /// <summary>
    /// The bytes are XInput's 16-bit values >> 8, so a game writing only
    /// multiples of 256 shows as every byte value; coarser steps show as a
    /// common divisor of the non-zero values.
    /// </summary>
    internal static string Quantisation(List<int> values)
    {
        if (values.Count == 0)
            return "n/a (all zero)";
        int g = 0;
        foreach (int v in values) g = Gcd(g, v);
        int distinct = values.Distinct().Count();
        return g <= 1
            ? $"{distinct} distinct non-zero values, no common step: the 16-bit values are at least multiples of 256 apart (ViGEm keeps only the high byte), so finer steps cannot be seen"
            : $"{distinct} distinct non-zero values, all multiples of {g} (16-bit steps of {g * 256})";
    }

    private static int Gcd(int a, int b) { while (b != 0) (a, b) = (b, a % b); return Math.Abs(a); }

    internal static double Correlation(IReadOnlyList<double> x, IReadOnlyList<double> y)
    {
        int n = Math.Min(x.Count, y.Count);
        double mx = 0, my = 0;
        for (int i = 0; i < n; i++) { mx += x[i]; my += y[i]; }
        mx /= n; my /= n;
        double sxy = 0, sxx = 0, syy = 0;
        for (int i = 0; i < n; i++)
        {
            double dx = x[i] - mx, dy = y[i] - my;
            sxy += dx * dy; sxx += dx * dx; syy += dy * dy;
        }
        return sxx <= 0 || syy <= 0 ? double.NaN : sxy / Math.Sqrt(sxx * syy);
    }
}
