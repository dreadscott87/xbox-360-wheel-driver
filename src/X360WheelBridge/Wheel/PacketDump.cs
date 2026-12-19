using System.Diagnostics;

namespace X360WheelBridge.Wheel;

/// <summary>
/// <c>run --dump-in &lt;file&gt;</c>: every raw IN packet, straight off the pipe
/// before any parsing, and every OUT packet as written (toggle bit applied),
/// appended one per line: <c>milliseconds IN|OUT hex</c>. The periodic
/// <c>00 00 00 F0</c> status packet is collapsed: an identical repeat of the
/// last one is counted, not written, and the count goes out with the next one
/// written (at least every 5 s).
/// </summary>
/// <remarks>
/// Never blocks the USB reader or the force path: lines go through a
/// <see cref="NonBlockingConsole"/> (bounded queue, background writer, drops
/// counted in the file) whose sink is the file.
/// </remarks>
public sealed class PacketDump : IDisposable
{
    private const double StatusEveryMs = 5000;

    private readonly StreamWriter _file;
    private readonly NonBlockingConsole _queue;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private byte[]? _lastStatus;
    private double _lastStatusWrittenMs = double.NegativeInfinity;
    private int _statusRepeats;

    public string Path { get; }

    public PacketDump(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        _file = new StreamWriter(new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true,   // a crash or a killed window keeps everything up to here
        };
        _queue = new NonBlockingConsole(text => _file.Write(text), capacity: 65536);
        _queue.WriteLine($"# WheelBridge packet dump started {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}; ms since start, direction, hex");
    }

    /// <summary>A raw IN transfer, exactly as read. Reader thread.</summary>
    public void In(byte[] buffer, int length)
    {
        double now = _clock.Elapsed.TotalMilliseconds;
        var span = buffer.AsSpan(0, length);
        string suffix = "";

        if (length >= 4 && span[0] == 0x00 && span[1] == 0x00 && span[2] == 0x00 && span[3] == 0xF0)
        {
            lock (_gate)
            {
                if (_lastStatus is not null && span.SequenceEqual(_lastStatus) && now - _lastStatusWrittenMs < StatusEveryMs)
                {
                    _statusRepeats++;
                    return;
                }
                if (_statusRepeats > 0)
                    suffix = $"   (+{_statusRepeats} identical before this)";
                _statusRepeats = 0;
                _lastStatus = span.ToArray();
                _lastStatusWrittenMs = now;
            }
        }

        _queue.WriteLine($"{now,10:0.000} IN  {Convert.ToHexString(span)}{suffix}");
    }

    /// <summary>A failed IN read other than the normal idle timeout.</summary>
    public void InError(int win32Error) =>
        _queue.WriteLine($"{_clock.Elapsed.TotalMilliseconds,10:0.000} IN! read failed, Win32 error {win32Error}");

    /// <summary>An OUT packet as written. <paramref name="ok"/>: WinUsb_WritePipe succeeded.</summary>
    public void Out(ReadOnlySpan<byte> packet, bool ok) =>
        _queue.WriteLine($"{_clock.Elapsed.TotalMilliseconds,10:0.000} OUT {Convert.ToHexString(packet)}{(ok ? "" : "   (WRITE FAILED)")}");

    public void Dispose()
    {
        _queue.WriteLine($"# dump closed; {_queue.Dropped} line(s) dropped");
        _queue.Flush(TimeSpan.FromSeconds(2));
        _queue.Dispose();
        try { _file.Dispose(); } catch { }
    }
}
